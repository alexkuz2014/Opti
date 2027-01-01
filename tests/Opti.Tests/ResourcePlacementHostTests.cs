using System.Buffers.Binary;
using System.Collections.Immutable;
using Opti.Native;
using Opti.ViewModels;
using Opti.Workflow.Game;
using Opti.Workflow.Resources;

namespace Opti.Tests;

public sealed class ResourcePlacementHostTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-placement-page-");
    public void Dispose() => _dir.Delete(recursive: true);

    [Fact]
    public async Task PlacementNeedsBothExplicitSelectionsAndRestoresOnForegroundEvenAfterNavigation()
    {
        var (main, services, control) = Setup();
        var page = main.Resources;
        ResourceNavigationTests.Open(main);
        Assert.Equal(0, control.Reads);
        Review(page);
        Assert.Empty(control.Writes);
        services.Confirm = (_, message) =>
        {
            Assert.Contains("не жёсткое закрепление", message);
            Assert.Empty(control.Writes);
            return Task.FromResult(true);
        };
        await page.ApplyCpuPlacementCommand.ExecuteAsync(null);
        Assert.True(page.CanRestorePlacement);
        Assert.False(page.ReviewFocusCommand.CanExecute(null));
        Assert.False(page.ReviewTrimCommand.CanExecute(null));
        Assert.Equal(new uint[] { 10, 11 }, Assert.Single(control.Writes));
        page.BackToTweaksCommand.Execute(null);
        control.IsBackground = false;
        page.ObserveBackgroundFocus();
        Assert.Equal(2, control.Writes.Count);
        Assert.Empty(control.Writes[1]);
        Assert.Contains("Возврат предыдущих CPU Sets подтверждён", page.PlacementObservation);
        page.ShutdownBackgroundFocus();
        Assert.Equal(2, control.Writes.Count);
    }

    [Fact]
    public async Task PlacementCannotWriteWhenUserDeclinesOrLeavesDuringConfirmation()
    {
        var (main, services, control) = Setup();
        var page = main.Resources;
        ResourceNavigationTests.Open(main);
        Review(page);
        services.Confirm = (_, _) => Task.FromResult(false);
        await page.ApplyCpuPlacementCommand.ExecuteAsync(null);
        Assert.Empty(control.Writes);
        Review(page);
        services.Confirm = (_, _) =>
        {
            page.BackToTweaksCommand.Execute(null);
            return Task.FromResult(true);
        };
        await page.ApplyCpuPlacementCommand.ExecuteAsync(null);
        Assert.Empty(control.Writes);
        Assert.Empty(page.PlacementTargets);
    }

    [Fact]
    public async Task PlacementCommandRefusesCacheChangeDuringFinalWriterSetup()
    {
        var (main, services, control) = Setup();
        var page = main.Resources;
        ResourceNavigationTests.Open(main);
        Review(page);
        services.Confirm = (_, _) => Task.FromResult(true);
        control.ChangeTopologyAtWriterOpen = true;
        await page.ApplyCpuPlacementCommand.ExecuteAsync(null);
        Assert.Empty(control.Writes);
        Assert.False(page.CanRestorePlacement);
        Assert.Contains("изменений CPU Sets не наблюдалось", page.PlacementObservation);
        Assert.Empty(page.PlacementTargets);
        // New explicit review succeeds; no automatic retry after the stale confirmation.
        control.ChangeTopologyAtWriterOpen = false;
        Review(page);
        await page.ApplyCpuPlacementCommand.ExecuteAsync(null);
        Assert.True(page.CanRestorePlacement);
        Assert.Single(control.Writes);
        page.ShutdownBackgroundFocus();
        Assert.Equal(2, control.Writes.Count);
        Assert.Empty(control.Writes[1]);
    }

    private static void Review(ResourcesViewModel page)
    {
        page.ListPlacementTargetsCommand.Execute(null);
        Assert.Null(page.SelectedPlacementTarget);
        Assert.False(page.ReviewCpuPlacementCommand.CanExecute(null));
        page.SelectedPlacementTarget = Assert.Single(page.PlacementTargets);
        page.ReviewCpuPlacementCommand.Execute(null);
        Assert.Null(page.SelectedPlacementChoice);
        Assert.False(page.ApplyCpuPlacementCommand.CanExecute(null));
        page.SelectedPlacementChoice = page.PlacementChoices.First();
    }

    private (MainViewModel, ViewModelTests.FakeServices, ProcessControl) Setup()
    {
        var services = new ViewModelTests.FakeServices(_dir.FullName, "fresh-install",
            _ => throw new InvalidOperationException("No benchmark"));
        var control = new ProcessControl();
        services.Processes = control;
        return (new MainViewModel(services), services, control);
    }

    private sealed class ProcessControl : IProcessControl, ICpuSetPlatform, ICpuSetProcessScope
    {
        private CpuSetProcessIdentity Bound => new(Selection.ProcessId, Selection.CreatedFileTime, 1, "test-user", "test-paint");
        private BackgroundFocusProcess Selection { get; } = new(BackgroundFocusApp.Paint, int.MaxValue, 1, 1, 1);
        public int Reads { get; private set; }
        public List<ImmutableArray<uint>> Writes { get; } = [];
        public bool IsBackground { get; set; } = true;
        public bool ChangeTopologyAtWriterOpen { get; set; }
        private bool _changedTopology;
        public IReadOnlyList<ProcInfo> List() => [];
        public IReadOnlyList<BackgroundFocusProcess>? ListCpuSetCandidates() { Reads++; return [Selection]; }
        public CpuSetDistribution? CreateCpuSetPlacement(BackgroundFocusProcess selected, TimeProvider? clock = null) =>
            selected == Selection ? new(this, Bound, clock) : null;

        public CpuSetTopology? ReadTopology() => CpuSetTopologyNative.Decode(
            [.. Row(10, 0), .. Row(11, 1), .. Row(12, 2, _changedTopology ? (byte)1 : (byte)0), .. Row(13, 3)], [4]);

        private static byte[] Row(uint id, byte index, byte cache = 0)
        {
            var bytes = new byte[32];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, 32);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), id);
            bytes[14] = bytes[15] = index;
            bytes[16] = cache;
            bytes[18] = (byte)(index / 2);
            return bytes;
        }

        public ICpuSetProcessScope? Open(CpuSetProcessIdentity expected, bool forWrite)
        {
            if (expected != Bound) return null;
            if (forWrite && ChangeTopologyAtWriterOpen) _changedTopology = true;
            return this;
        }
        public CpuSetProcessObservation Observe() => new(CpuSetTargetState.Eligible, Bound, CpuSetOtherPolicy.WindowsDefault,
            new(0, 15, 15), Writes.Count == 0 ? [] : Writes[^1], IsBackground);
        public bool TrySetDefaults(ImmutableArray<uint> ids, CpuSetTopology? reviewedTopology = null)
        {
            if (!ids.IsEmpty && !ProcessPowerNative.MatchesReviewedCpuSetTopology(ReadTopology(), reviewedTopology, ids)) return false;
            Writes.Add(ids); return true;
        }
        public void Dispose() { }
    }
}
