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
        var text = Path.Combine(_fixture.FullName, "report.txt");
        await File.WriteAllTextAsync(text, "{}");
        var directory = Directory.CreateDirectory(Path.Combine(_fixture.FullName, "fake.json"));
        Assert.Null(await StuttometerReportFile.ReadAsync(text));
        Assert.Null(await StuttometerReportFile.ReadAsync(Path.Combine(_fixture.FullName, "missing.json")));
        Assert.Null(await StuttometerReportFile.ReadAsync(directory.FullName));
        var empty = Path.Combine(_fixture.FullName, "empty.json");
        await File.WriteAllBytesAsync(empty, []);
        Assert.Null(await StuttometerReportFile.ReadAsync(empty));
    }

    [Fact]
    public async Task PreCancelledInputRemainsCancelled()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            StuttometerReportFile.ReadAsync(Path.Combine(_fixture.FullName, "ignored.json"), new CancellationToken(true)));
    }

    public void Dispose() => _fixture.Delete(recursive: true);
}
