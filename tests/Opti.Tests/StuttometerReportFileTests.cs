using System.Security.Cryptography;
using System.Text;
using Opti.Workflow.Stutter;

namespace Opti.Tests;

public sealed class StuttometerReportFileTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("opti-stutter-input-");

    [Theory]
    [InlineData("https://example.invalid/report.json")]
    [InlineData("//example.invalid/share/report.json")]
    [InlineData(@"\\example.invalid\share\report.json")]
    [InlineData("")]
    public async Task RemoteSyntaxOrMissingSelectionIsDeclinedBeforeFileAccess(string input)
    {
        Assert.Null(await StuttometerReportFile.ReadAsync(input));
    }

    [Fact]
    public async Task ExplicitLocalFileIsReadWithoutChangingItOrCreatingOutput()
    {
        const string fixture = """
            {"session_schema":"1.1","reports":[{}]}
            """;
        var path = Path.Combine(_fixture.FullName, "synthetic.JSON");
        await File.WriteAllTextAsync(path, fixture);

        var result = Assert.IsType<StuttometerImportResult>(await StuttometerReportFile.ReadAsync(path));
        Assert.Equal(StuttometerImportStatus.Success, result.Status);
        Assert.Equal(1, result.Summary!.DetailCount);
        Assert.Equal(fixture, await File.ReadAllTextAsync(path));
        Assert.Single(_fixture.GetFiles());
    }

    [Fact]
    public async Task WrongExtensionMissingFileEmptyFileAndDirectoryAreDeclined()
    {
        var text = Path.Combine(_fixture.FullName, "report.log");
        await File.WriteAllTextAsync(text, "{}");
        var directory = Directory.CreateDirectory(Path.Combine(_fixture.FullName, "fake.json"));
        Assert.Null(await StuttometerReportFile.ReadAsync(text));
        Assert.Null(await StuttometerReportFile.ReadAsync(Path.Combine(_fixture.FullName, "missing.json")));
        Assert.Null(await StuttometerReportFile.ReadAsync(directory.FullName));
        var empty = Path.Combine(_fixture.FullName, "empty.json");
        await File.WriteAllBytesAsync(empty, []);
        Assert.Null(await StuttometerReportFile.ReadAsync(empty));
    }

    [Theory]
    [InlineData("{\"session_schema\":\"1.1\",\"reports\":[{}]}", StuttometerImportStatus.Success)]
    [InlineData("{\"session_schema\":\"2.7\",\"reports\":[]}", StuttometerImportStatus.UnsupportedSchema)]
    [InlineData("{\"reports\":[", StuttometerImportStatus.InvalidJson)]
    public async Task ExplicitTxtReportUsesExactlyTheBoundedJsonParser(string content, StuttometerImportStatus expected)
    {
        var path = Path.Combine(_fixture.FullName, "selected.TXT");
        await File.WriteAllTextAsync(path, content);
        var result = Assert.IsType<StuttometerImportResult>(await StuttometerReportFile.ReadAsync(path));
        Assert.Equal(expected, result.Status);
        Assert.Equal(content, await File.ReadAllTextAsync(path));
        Assert.Null(await StuttometerReportFile.ReadEventStreamAsync(path));
        Assert.Single(_fixture.GetFiles());
    }

    [Fact]
    public async Task OversizedTxtIsRejectedBySameLimit()
    {
        var path = Path.Combine(_fixture.FullName, "oversize.txt");
        using (var stream = File.Create(path)) stream.SetLength(StuttometerSessionImport.MaximumBytes + 1L);
        var result = Assert.IsType<StuttometerImportResult>(await StuttometerReportFile.ReadAsync(path));
        Assert.Equal(StuttometerImportStatus.TooLarge, result.Status);
        Assert.Null(result.Summary);
    }

    [Fact]
    public async Task PreCancelledInputRemainsCancelled()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            StuttometerReportFile.ReadAsync(Path.Combine(_fixture.FullName, "ignored.json"), new CancellationToken(true)));
    }

    [Fact]
    public async Task LargerThanTenMiBLocalReportIsReadOnlyAndSummarizedWithoutRawContent()
    {
        var path = Path.Combine(_fixture.FullName, "synthetic-large.json");
        await WriteLargeFixtureAsync(path);
        string before = await FileHash(path);
        var values = new List<StuttometerImportProgress>();
        var result = Assert.IsType<StuttometerImportResult>(await StuttometerReportFile.ReadAsync(path,
            new InlineProgress(values.Add), CancellationToken.None));
        Assert.Equal(StuttometerImportStatus.Success, result.Status);
        Assert.Equal(500, result.Summary!.DetailCount);
        Assert.Equal(1200L, result.Summary.SummaryCount);
        Assert.Null(result.Summary.IsPartial);
        Assert.Null(result.Summary.FramesPerSecond);
        Assert.Equal(before, await FileHash(path));
        Assert.Single(_fixture.GetFiles());
        Assert.Equal(new StuttometerImportProgress(0, checked((int)new FileInfo(path).Length)), values[0]);
        Assert.Equal(new FileInfo(path).Length, (long)values[^1].BytesRead);
        Assert.InRange(values.Count, 2, 65);
    }

    [Fact]
    public async Task CancelDuringActualLargeFileReadReleasesHandleWithoutChangingFile()
    {
        var path = Path.Combine(_fixture.FullName, "cancel-large.json");
        await WriteLargeFixtureAsync(path);
        string before = await FileHash(path);
        using var cancel = new CancellationTokenSource();
        var progress = new InlineProgress(p =>
        {
            if (p.BytesRead >= 1024 * 1024) cancel.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            StuttometerReportFile.ReadAsync(path, progress, cancel.Token));
        Assert.Equal(before, await FileHash(path));
        using var opened = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Single(_fixture.GetFiles());
    }

    [Fact]
    public async Task ChangedLocalFileMetadataDoesNotPublishResult()
    {
        var path = Path.Combine(_fixture.FullName, "changing.json");
        await File.WriteAllTextAsync(path, "{\"session_schema\":1.1,\"reports\":[]}");
        var initial = File.GetLastWriteTimeUtc(path);
        bool writerDenied = false;
        var result = await StuttometerReportFile.ReadLocalAsync(path, [".json", ".txt"], async (input, ct) =>
        {
            var parsed = await StuttometerSessionImport.ReadAsync(input, ct);
            try { File.SetLastWriteTimeUtc(path, initial.AddHours(-2)); }
            catch (Exception ex) when (OperatingSystem.IsWindows() && ex is (IOException or UnauthorizedAccessException))
            { writerDenied = true; }
            return parsed;
        }, CancellationToken.None, () => new StuttometerImportResult(StuttometerImportStatus.SourceChanged));
        if (writerDenied)
        {
            // Normal Windows sharing can deny the metadata writer before the file changes.
            Assert.Equal(initial, File.GetLastWriteTimeUtc(path));
            Assert.Equal(StuttometerImportStatus.Success, result!.Status);
        }
        else
        {
            Assert.NotEqual(initial, File.GetLastWriteTimeUtc(path));
            Assert.Equal(new StuttometerImportResult(StuttometerImportStatus.SourceChanged), result);
        }
    }

    [Fact]
    public async Task LocalLeafAndAncestorLinksAreDeclined()
    {
        // Windows symlink creation may require separate administrator/Developer Mode authorization.
        if (OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateDirectory(Path.Combine(_fixture.FullName, "ordinary"));
        var actual = Path.Combine(directory.FullName, "report.json");
        await File.WriteAllTextAsync(actual, "{\"session_schema\":1.1,\"reports\":[]}");
        var leaf = Path.Combine(_fixture.FullName, "link.json");
        File.CreateSymbolicLink(leaf, actual);
        var ancestor = Directory.CreateSymbolicLink(Path.Combine(_fixture.FullName, "linked-dir"), directory.FullName);
        Assert.Null(await StuttometerReportFile.ReadAsync(leaf));
        Assert.Null(await StuttometerReportFile.ReadAsync(Path.Combine(ancestor.FullName, "report.json")));
        Assert.Equal(StuttometerImportStatus.Success, (await StuttometerReportFile.ReadAsync(actual))!.Status);
    }

    // Schema-shaped synthetic reports of realistic aggregate size, not padding or a raw user export.
    // Unknown detailed fields are deliberately ignored; only the 500 report objects and summary are returned.
    internal static async Task WriteLargeFixtureAsync(string path)
    {
        const string sample = "{\"interval_ms\":16.67,\"state\":\"synthetic sample\",\"counter\":2}";
        string report = "{\"samples\":[" + string.Join(',', Enumerable.Repeat(sample, 420)) + "]}";
        await using var writer = new StreamWriter(path, append: false, new UTF8Encoding(false));
        await writer.WriteAsync("{\"session_schema\":\"1.1\",\"tool_version\":\"0.16.2\",\"reports\":[");
        for (int i = 0; i < 500; i++)
        {
            if (i > 0) await writer.WriteAsync(",");
            await writer.WriteAsync(report);
        }
        await writer.WriteAsync("],\"benchmark_summary\":{\"schema_version\":\"1.5\",\"total_triggers\":1200}}");
        await writer.FlushAsync();
        Assert.InRange(new FileInfo(path).Length, 10 * 1024 * 1024L + 1, StuttometerSessionImport.MaximumBytes);
    }

    private static async Task<string> FileHash(string path)
    {
        await using var input = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(input));
    }
    private sealed class InlineProgress(Action<StuttometerImportProgress> report) : IProgress<StuttometerImportProgress>
    {
        public void Report(StuttometerImportProgress value) => report(value);
    }

    public void Dispose() => _fixture.Delete(recursive: true);
}
