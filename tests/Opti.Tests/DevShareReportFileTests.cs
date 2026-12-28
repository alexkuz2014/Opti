using System.Text;
using System.Text.Json;
using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Profile;
using Opti.Workflow.Dev;

namespace Opti.Tests;

// All filesystem paths below are disposable synthetic fixtures. The .exe file is text, never executed.
public sealed class DevShareReportFileTests : IDisposable
{
    private const string Secret = "Synthetic-Private-Value-Do-Not-Export-21819";
    private static readonly DateTimeOffset Created = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-dev-share-");
    private string Exe => Path.Combine(_root.FullName, "Opti.Dev.exe");
    private string Folder => Path.Combine(_root.FullName, DevShareReportFile.PortableFolderName);
    public DevShareReportFileTests() => File.WriteAllText(Exe, "fixture only; not executable");
    public void Dispose() => _root.Delete(recursive: true);

    private static DevShareReport Report()
    {
        var profile = new SystemProfile
        {
            Label = Secret,
            CollectedAt = Created,
            CollectorErrors = [Secret],
            Background = new() { StartupItems = [new StartupItem { Name = Secret, Command = Secret, Location = Secret, ApprovedKey = Secret }] },
            NetSettings = new() { ProxyServer = Secret, ActiveVpnAdapters = [Secret] },
            Memory = new() { TotalMb = 16000 },
        };
        var analysis = new AnalysisResult
        {
            Profile = profile,
            Findings = [new Finding { Id = Secret, Title = Secret, Explanation = Secret, Severity = Severity.Advice,
                Evidence = [Secret], FixIds = [Secret], ManualSteps = [Secret], Links = [Secret] }],
        };
        return DevShareReport.Build(analysis, DevShareBuildIdentity.FromAssembly(null), Created, Created);
    }

    private string Snapshot(int index) => Path.Combine(Folder, $"report-{index:00}.json");
    private string Pending(int index) => Path.Combine(Folder, $".opti-dev-report-{index:00}.pending");
    private static byte[] PreviewBytes(DevShareReportFile file) => new UTF8Encoding(false, true).GetBytes(file.PreviewText);
    private void AssertRootUntouched()
    {
        Assert.Equal(Exe, Assert.Single(Directory.GetFileSystemEntries(_root.FullName)));
        Assert.Equal("fixture only; not executable", File.ReadAllText(Exe));
    }

    [Fact]
    public void PreviewAndInspectNeverCreateAnything_ExactBytePublicationNoPrivateValues()
    {
        var report = Report();
        var file = DevShareReportFile.Prepare(report);
        Assert.True(file.IsReady);
        Assert.Equal(DevShareReportSaveStatus.Ready, file.PreparationStatus);
        Assert.Equal(report.ToJson(), file.PreviewText);
        Assert.InRange(file.ByteCount, 1, DevShareReportFile.MaximumBytes);
        Assert.Equal(PreviewBytes(file).Length, file.ByteCount);
        Assert.False(DevShareReportFile.InspectPortableReportFolder(Exe).Available);
        AssertRootUntouched();

        var receipt = file.SavePortableSnapshot(Exe);
        Assert.True(receipt.Saved, receipt.SafeMessage);
        Assert.Equal("report-01.json", receipt.SnapshotFileName);
        Assert.Contains(receipt.SnapshotFileName, receipt.SafeMessage);
        var path = Assert.Single(Directory.GetFileSystemEntries(Folder));
        Assert.Equal(Snapshot(1), path);
        Assert.Equal(PreviewBytes(file), File.ReadAllBytes(path));
        Assert.DoesNotContain(Secret, file.PreviewText);
        Assert.DoesNotContain(_root.FullName, file.PreviewText);
        Assert.DoesNotContain(_root.FullName, receipt.SafeMessage);
        using var json = JsonDocument.Parse(File.ReadAllBytes(path));
        Assert.Equal(JsonValueKind.Object, json.RootElement.ValueKind);
        var inspected = DevShareReportFile.InspectPortableReportFolder(Exe);
        Assert.True(inspected.Available);
        Assert.Equal(Folder, inspected.FolderPath);
        Assert.Contains("файлы не проверялись", inspected.SafeMessage);
        Assert.Equal(2, Directory.GetFileSystemEntries(_root.FullName).Length);
        Assert.Equal("fixture only; not executable", File.ReadAllText(Exe));
    }

    [Fact]
    public void CancelBeforeWriteAndInvalidProjectionLeaveNoFolderOrState()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var file = DevShareReportFile.Prepare(Report());
        Assert.Equal(DevShareReportSaveStatus.Cancelled, file.SavePortableSnapshot(Exe, cancellation.Token).Status);
        var invalid = DevShareReportFile.Prepare(null!);
        Assert.False(invalid.IsReady);
        Assert.Empty(invalid.PreviewText);
        Assert.Equal(DevShareReportSaveStatus.InvalidReport, invalid.SavePortableSnapshot(Exe).Status);
        AssertRootUntouched();
    }

    [Fact]
    public void ExistingUserFilesAndPendingReservationsAreNeverAdoptedOrOverwritten()
    {
        Directory.CreateDirectory(Folder);
        string unknown = Path.Combine(Folder, "user-keep.txt");
        File.WriteAllText(unknown, Secret);
        File.WriteAllText(Snapshot(1), "older user file");
        File.WriteAllText(Pending(2), "unowned reservation");
        var file = DevShareReportFile.Prepare(Report());
        var receipt = file.SavePortableSnapshot(Exe);
        Assert.True(receipt.Saved, receipt.SafeMessage);
        Assert.Equal("report-03.json", receipt.SnapshotFileName);
        Assert.Equal("older user file", File.ReadAllText(Snapshot(1)));
        Assert.Equal("unowned reservation", File.ReadAllText(Pending(2)));
        Assert.Equal(Secret, File.ReadAllText(unknown));
        Assert.Equal(PreviewBytes(file), File.ReadAllBytes(Snapshot(3)));
        Assert.Equal(4, Directory.GetFileSystemEntries(Folder).Length);
    }

    [Fact]
    public async Task RepeatedCompletionEventsUseBoundedImmutableSlotsNeverRotateOthers()
    {
        var file = DevShareReportFile.Prepare(Report());
        var results = await Task.WhenAll(Enumerable.Range(0, DevShareReportFile.MaximumSnapshots + 4)
            .Select(_ => Task.Run(() => file.SavePortableSnapshot(Exe))));
        Assert.Equal(DevShareReportFile.MaximumSnapshots, results.Count(x => x.Saved));
        Assert.Equal(4, results.Count(x => x.Status == DevShareReportSaveStatus.CapacityReached));
        Assert.All(results.Where(x => !x.Saved), x => Assert.Null(x.SnapshotFileName));
        Assert.Equal(DevShareReportFile.MaximumSnapshots, results.Where(x => x.Saved).Select(x => x.SnapshotFileName).Distinct().Count());
        Assert.Equal(DevShareReportFile.MaximumSnapshots, Directory.GetFileSystemEntries(Folder).Length);
        for (int i = 1; i <= DevShareReportFile.MaximumSnapshots; i++)
        {
            Assert.Equal(PreviewBytes(file), File.ReadAllBytes(Snapshot(i)));
            Assert.False(File.Exists(Pending(i)));
        }
        Assert.Equal(DevShareReportSaveStatus.CapacityReached, file.SavePortableSnapshot(Exe).Status);
    }

    [Fact]
    public void InvalidPortablePathShapesAndMissingExeHaveNoFallback()
    {
        var file = DevShareReportFile.Prepare(Report());
        // Static path-shape refusals only. None of these refer to a real server or device.
        string[] invalid = ["Opti.Dev.exe", @"\\fixture.invalid\share\Opti.Dev.exe", @"\\?\C:\fixture\Opti.Dev.exe",
            @"\\.\fixture", Exe + ":fixture", _root.FullName + Path.DirectorySeparatorChar + "." + Path.DirectorySeparatorChar + "Opti.Dev.exe",
            Path.Combine(_root.FullName, "NUL.exe"), Path.Combine(_root.FullName, "missing.exe")];
        foreach (var value in invalid)
        {
            var receipt = file.SavePortableSnapshot(value);
            Assert.Equal(DevShareReportSaveStatus.InvalidDestination, receipt.Status);
            Assert.DoesNotContain(value, receipt.SafeMessage);
            Assert.DoesNotContain(_root.FullName, receipt.SafeMessage);
            Assert.False(DevShareReportFile.InspectPortableReportFolder(value).Available);
        }
        AssertRootUntouched();
    }

    [Fact]
    public void UnrelatedFileAtFolderPathAndDirectoryAtReservedSlotAreNotRemoved()
    {
        var file = DevShareReportFile.Prepare(Report());
        File.WriteAllText(Folder, "owned by fixture user");
        Assert.Equal(DevShareReportSaveStatus.InvalidDestination, file.SavePortableSnapshot(Exe).Status);
        Assert.Equal("owned by fixture user", File.ReadAllText(Folder));
        Assert.False(DevShareReportFile.InspectPortableReportFolder(Exe).Available);
        File.Delete(Folder); // only our fixture resets its own synthetic input
        Directory.CreateDirectory(Snapshot(1));
        Assert.Equal(DevShareReportSaveStatus.InvalidDestination, file.SavePortableSnapshot(Exe).Status);
        Assert.Equal(Snapshot(1), Assert.Single(Directory.GetFileSystemEntries(Folder)));
        Assert.Empty(Directory.GetFileSystemEntries(Snapshot(1)));
    }

    [Fact]
    public void LinkedReportFolderOrReservedSlotCannotRedirectPublication()
    {
        if (!OperatingSystem.IsLinux()) return; // Windows link privileges and actual reparse acceptance are a separate native gate.
        var file = DevShareReportFile.Prepare(Report());
        string outside = Directory.CreateDirectory(Path.Combine(_root.FullName, "isolated-other-folder")).FullName;
        string protectedFile = Path.Combine(outside, "fixture.txt");
        File.WriteAllText(protectedFile, "unrelated fixture");
        Directory.CreateSymbolicLink(Folder, outside);
        Assert.Equal(DevShareReportSaveStatus.InvalidDestination, file.SavePortableSnapshot(Exe).Status);
        Assert.False(DevShareReportFile.InspectPortableReportFolder(Exe).Available);
        Assert.Equal(protectedFile, Assert.Single(Directory.GetFileSystemEntries(outside)));
        Directory.Delete(Folder); // our own synthetic link only; not the linked directory contents
        Directory.CreateDirectory(Folder);
        File.CreateSymbolicLink(Snapshot(1), protectedFile);
        Assert.Equal(DevShareReportSaveStatus.InvalidDestination, file.SavePortableSnapshot(Exe).Status);
        Assert.Equal(Snapshot(1), Assert.Single(Directory.GetFileSystemEntries(Folder)));
        Assert.Equal("unrelated fixture", File.ReadAllText(protectedFile));
    }

    [Fact]
    public void LinkedExecutableAncestorIsRejectedBeforeFolderCreation()
    {
        if (!OperatingSystem.IsLinux()) return;
        string actual = Directory.CreateDirectory(Path.Combine(_root.FullName, "actual")).FullName;
        string actualExe = Path.Combine(actual, "Opti.Dev.exe");
        File.WriteAllText(actualExe, "fixture executable path only");
        string link = Path.Combine(_root.FullName, "linked");
        Directory.CreateSymbolicLink(link, actual);
        var file = DevShareReportFile.Prepare(Report());
        var receipt = file.SavePortableSnapshot(Path.Combine(link, "Opti.Dev.exe"));
        Assert.Equal(DevShareReportSaveStatus.InvalidDestination, receipt.Status);
        Assert.Equal(actualExe, Assert.Single(Directory.GetFileSystemEntries(actual)));
        Assert.Equal("fixture executable path only", File.ReadAllText(actualExe));
    }
}
