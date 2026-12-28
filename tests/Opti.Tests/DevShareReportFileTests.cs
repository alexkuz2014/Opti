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
        var collision = file.SavePortableSnapshot(Exe);
        Assert.Equal(DevShareReportSaveStatus.InvalidDestination, collision.Status);
        Assert.Equal(DevShareDestinationIssue.ReportFolderOccupied, collision.DestinationIssue);
        Assert.Equal("owned by fixture user", File.ReadAllText(Folder));
        Assert.False(DevShareReportFile.InspectPortableReportFolder(Exe).Available);
        File.Delete(Folder); // only our fixture resets its own synthetic input
        Directory.CreateDirectory(Snapshot(1));
        var wrongSlot = file.SavePortableSnapshot(Exe);
        Assert.Equal(DevShareReportSaveStatus.InvalidDestination, wrongSlot.Status);
        Assert.Equal(DevShareDestinationIssue.ReservedSlotUnsafe, wrongSlot.DestinationIssue);
        Assert.NotEqual(collision.SafeMessage, wrongSlot.SafeMessage);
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
        var linkedFolder = file.SavePortableSnapshot(Exe);
        Assert.Equal(DevShareReportSaveStatus.InvalidDestination, linkedFolder.Status);
        Assert.Equal(DevShareDestinationIssue.ReparseOrSpecialEntry, linkedFolder.DestinationIssue);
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
        Assert.Equal(DevShareDestinationIssue.ReparseOrSpecialEntry, receipt.DestinationIssue);
        Assert.Equal(actualExe, Assert.Single(Directory.GetFileSystemEntries(actual)));
        Assert.Equal("fixture executable path only", File.ReadAllText(actualExe));
    }

    [Fact]
    public void Fixed_failure_categories_keep_path_shape_missing_executable_and_missing_parent_distinct()
    {
        var file = DevShareReportFile.Prepare(Report());
        var missing = Path.Combine(_root.FullName, "missing.exe");
        var missingParent = Path.Combine(_root.FullName, "unused-fixture-parent", "Opti.Dev.exe");
        var relative = file.SavePortableSnapshot("Opti.Dev.exe");
        var missingExe = file.SavePortableSnapshot(missing);
        var missingDir = file.SavePortableSnapshot(missingParent);
        Assert.Equal(DevShareDestinationIssue.UnsupportedExecutablePath, relative.DestinationIssue);
        Assert.Equal(DevShareDestinationIssue.ExecutableMissing, missingExe.DestinationIssue);
        Assert.Equal(DevShareDestinationIssue.AncestorMissingOrNotDirectory, missingDir.DestinationIssue);
        foreach (var receipt in new[] { relative, missingExe, missingDir })
        {
            Assert.Equal(DevShareReportSaveStatus.InvalidDestination, receipt.Status);
            Assert.Null(receipt.SnapshotFileName);
            Assert.DoesNotContain(_root.FullName, receipt.SafeMessage);
            Assert.Contains("Другая папка не используется", receipt.SafeMessage);
        }
        Assert.Equal(3, new[] { relative.SafeMessage, missingExe.SafeMessage, missingDir.SafeMessage }.Distinct().Count());
        var inspect = DevShareReportFile.InspectPortableReportFolder(Exe);
        Assert.False(inspect.Available);
        Assert.Equal(DevShareDestinationIssue.ReportFolderMissing, inspect.DestinationIssue);
        AssertRootUntouched(); // neither inspecting nor reporting a failed path creates a fallback
    }

    [Fact]
    public async Task Ordinary_missing_report_folder_is_recreated_on_next_completion_no_reuse_of_moved_files()
    {
        var original = DevShareReportFile.Prepare(Report());
        Assert.True(original.SavePortableSnapshot(Exe).Saved);
        var moved = Path.Combine(_root.FullName, "operator-moved-fixture-reports");
        Directory.Move(Folder, moved); // synthetic owner moving its own folder after publication
        string old = Path.Combine(moved, "report-01.json");
        var marker = Path.Combine(moved, "keep-fixture.txt");
        File.WriteAllText(marker, Secret);
        Assert.Equal(PreviewBytes(original), File.ReadAllBytes(old));
        Assert.Equal(DevShareDestinationIssue.ReportFolderMissing, DevShareReportFile.InspectPortableReportFolder(Exe).DestinationIssue);
        Assert.False(Directory.Exists(Folder)); // opening/inspecting never recreates
        var next = DevShareReportFile.Prepare(DevShareReport.Build(null, DevShareBuildIdentity.Unknown, Created.AddMinutes(1)));
        Assert.NotEqual(original.PreviewText, next.PreviewText);
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => next.SavePortableSnapshot(Exe))));
        Assert.All(results, result => Assert.True(result.Saved, result.SafeMessage));
        Assert.Equal(4, results.Select(r => r.SnapshotFileName).Distinct().Count());
        Assert.Equal(4, Directory.GetFiles(Folder).Length);
        Assert.All(Directory.GetFiles(Folder), path => Assert.Equal(PreviewBytes(next), File.ReadAllBytes(path)));
        Assert.Equal(PreviewBytes(original), File.ReadAllBytes(old));
        Assert.Equal(Secret, File.ReadAllText(marker));
        Assert.Equal(2, Directory.GetFiles(moved).Length);
        Directory.Delete(Folder, recursive: true); // synthetic owner removes its new temporary fixture folder
        var recreated = next.SavePortableSnapshot(Exe);
        Assert.True(recreated.Saved);
        Assert.Equal("report-01.json", recreated.SnapshotFileName);
        Assert.Equal(PreviewBytes(next), File.ReadAllBytes(Assert.Single(Directory.GetFiles(Folder))));
        Assert.Equal(PreviewBytes(original), File.ReadAllBytes(old));
    }

    [Fact]
    public void Report_folder_identity_is_relative_to_each_exact_ordinary_executable_not_a_previous_location()
    {
        var first = DevShareReportFile.Prepare(Report());
        Assert.True(first.SavePortableSnapshot(Exe).Saved);
        var other = Directory.CreateDirectory(Path.Combine(_root.FullName, "second-portable-fixture"));
        var otherExe = Path.Combine(other.FullName, "Opti.Dev.exe");
        File.WriteAllText(otherExe, "second text fixture only");
        var second = DevShareReportFile.Prepare(DevShareReport.Build(null, DevShareBuildIdentity.Unknown, Created.AddMinutes(2)));
        var saved = second.SavePortableSnapshot(otherExe);
        Assert.True(saved.Saved, saved.SafeMessage);
        Assert.Equal("report-01.json", saved.SnapshotFileName);
        var secondFolder = Path.Combine(other.FullName, DevShareReportFile.PortableFolderName);
        Assert.Equal(PreviewBytes(second), File.ReadAllBytes(Assert.Single(Directory.GetFiles(secondFolder))));
        Assert.Equal(PreviewBytes(first), File.ReadAllBytes(Assert.Single(Directory.GetFiles(Folder))));
        Assert.Equal(secondFolder, DevShareReportFile.InspectPortableReportFolder(otherExe).FolderPath);
        Assert.Equal(Folder, DevShareReportFile.InspectPortableReportFolder(Exe).FolderPath);
        Assert.Equal("second text fixture only", File.ReadAllText(otherExe));
    }


    [Fact]
    public void Missing_folder_before_reservation_rechecks_exactly_once_and_missing_twice_does_not_loop()
    {
        // Receipt fixtures only. The existing actual temp-folder tests verify directory creation and
        // immutable publication; no race or hostile filesystem behavior is reproduced here.
        var missing = new DevShareReportSaveResult(DevShareReportSaveStatus.InvalidDestination)
            { DestinationIssue = DevShareDestinationIssue.ReportFolderMissing };
        int calls = 0;
        var firstThenSaved = DevShareReportFile.RetryMissingFolderOnce(() => ++calls == 1 ? missing
            : new DevShareReportSaveResult(DevShareReportSaveStatus.Saved, 1), CancellationToken.None);
        Assert.Equal(2, calls);
        Assert.True(firstThenSaved.Saved);
        calls = 0;
        var twiceMissing = DevShareReportFile.RetryMissingFolderOnce(() => { calls++; return missing; }, CancellationToken.None);
        Assert.Equal(2, calls);
        Assert.Same(missing, twiceMissing);
    }

    [Theory]
    [InlineData(DevShareReportSaveStatus.Incomplete, DevShareDestinationIssue.ReportFolderMissing)]
    [InlineData(DevShareReportSaveStatus.Failed, DevShareDestinationIssue.ReportFolderMissing)]
    [InlineData(DevShareReportSaveStatus.InvalidDestination, DevShareDestinationIssue.ReparseOrSpecialEntry)]
    [InlineData(DevShareReportSaveStatus.InvalidDestination, DevShareDestinationIssue.ReportFolderOccupied)]
    [InlineData(DevShareReportSaveStatus.InvalidDestination, DevShareDestinationIssue.ReservedSlotUnsafe)]
    [InlineData(DevShareReportSaveStatus.InvalidDestination, DevShareDestinationIssue.AccessDenied)]
    [InlineData(DevShareReportSaveStatus.InvalidDestination, DevShareDestinationIssue.IoFailure)]
    [InlineData(DevShareReportSaveStatus.CapacityReached, null)]
    [InlineData(DevShareReportSaveStatus.Cancelled, null)]
    [InlineData(DevShareReportSaveStatus.Saved, null)]
    public void No_retry_when_reservation_might_have_occurred_or_other_issue_reported(DevShareReportSaveStatus status,
        DevShareDestinationIssue? issue)
    {
        var first = new DevShareReportSaveResult(status) { DestinationIssue = issue };
        int calls = 0;
        var receipt = DevShareReportFile.RetryMissingFolderOnce(() => { calls++; return first; }, CancellationToken.None);
        Assert.Equal(1, calls);
        Assert.Same(first, receipt);
    }

    [Fact]
    public void Cancellation_prevents_even_the_single_missing_folder_retry()
    {
        using var cancellation = new CancellationTokenSource();
        var first = new DevShareReportSaveResult(DevShareReportSaveStatus.InvalidDestination)
            { DestinationIssue = DevShareDestinationIssue.ReportFolderMissing };
        int calls = 0;
        var result = DevShareReportFile.RetryMissingFolderOnce(() => { calls++; cancellation.Cancel(); return first; }, cancellation.Token);
        Assert.Equal(1, calls);
        Assert.Same(first, result);
        var alreadyCancelled = DevShareReportFile.RetryMissingFolderOnce(() => { calls++; return first; }, cancellation.Token);
        Assert.Equal(1, calls);
        Assert.Equal(DevShareReportSaveStatus.Cancelled, alreadyCancelled.Status);
    }

}
