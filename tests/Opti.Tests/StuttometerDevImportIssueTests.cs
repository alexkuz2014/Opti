using Opti.ViewModels;
using Opti.Workflow.Dev;
using Opti.Workflow.Stutter;

namespace Opti.Tests;

public sealed class StuttometerDevImportIssueTests : IDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("opti-stuttometer-dev-receipt-");
    private (MainViewModel Main, ViewModelTests.FakeServices Host) Create()
    {
        var host = new ViewModelTests.FakeServices(_temp.FullName, "gta-majestic-pc", _ => 8);
        var main = new MainViewModel(host);
        main.Navigate(main.Stutter);
        return (main, host);
    }

    private static void AssertIssues(ViewModelTests.FakeServices host, params DevUiIssueCode[] codes)
    {
#if DEV
        Assert.Equal(codes.Select(code => (DevUiRoute.Stutter, code, DevUiRoute.Unknown)), host.DevUiIssues);
#else
        // Ordinary compilation physically omits both the DEV-only sink and import mapping.
        Assert.Null(typeof(MainViewModel).Assembly.GetType("Opti.ViewModels.IDevShareCompletionSink"));
        Assert.Null(typeof(StutterViewModel).GetMethod("StuttometerImportIssue",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static));
        Assert.DoesNotContain(typeof(ViewModelTests.FakeServices).GetInterfaces(),
            type => type.FullName == "Opti.ViewModels.IDevShareCompletionSink");
#endif
        Assert.Empty(host.Journal.GetAll());
        Assert.Empty(host.Opened);
    }

    [Theory]
    [InlineData(StuttometerImportStatus.InvalidJson, DevUiIssueCode.StuttometerImportInvalidJson)]
    [InlineData(StuttometerImportStatus.UnsupportedSchema, DevUiIssueCode.StuttometerImportUnsupportedSchema)]
    [InlineData(StuttometerImportStatus.InvalidShape, DevUiIssueCode.StuttometerImportInvalidShape)]
    [InlineData(StuttometerImportStatus.TooLarge, DevUiIssueCode.StuttometerImportTooLarge)]
    [InlineData(StuttometerImportStatus.TooManyReports, DevUiIssueCode.StuttometerImportTooManyReports)]
    [InlineData(StuttometerImportStatus.TokenTooLarge, DevUiIssueCode.StuttometerImportTokenTooLarge)]
    [InlineData(StuttometerImportStatus.TooManyTokens, DevUiIssueCode.StuttometerImportTooManyTokens)]
    [InlineData(StuttometerImportStatus.SourceChanged, DevUiIssueCode.StuttometerImportSourceChanged)]
    [InlineData(StuttometerImportStatus.Success, DevUiIssueCode.StuttometerImportUnreadable)] // success without summary
    [InlineData((StuttometerImportStatus)999, DevUiIssueCode.StuttometerImportUnreadable)]
    public async Task CurrentTerminalFailureReportsOnlyItsTypedReason(StuttometerImportStatus status, DevUiIssueCode code)
    {
        var (main, host) = Create();
        var page = main.Stutter;
        await page.ImportStuttometerReportAsync(() => "PRIVATE_PATH.json",
            (_, _) => Task.FromResult<StuttometerImportResult?>(new(status)));
        Assert.NotEmpty(page.StuttometerReportAnnouncement);
        Assert.DoesNotContain("PRIVATE_PATH", page.StuttometerReportAnnouncement);
        Assert.False(page.HasStuttometerLocalDetails);
        Assert.False(page.IsImportingStuttometer);
        Assert.Null(main.Session);
        AssertIssues(host, code);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task NullAndExpectedReadExceptionsUseUnreadableWithoutExceptionData(int kind)
    {
        var (main, host) = Create();
        var page = main.Stutter;
        await page.ImportStuttometerReportAsync(() => "PRIVATE_PATH.json", (_, _) => kind switch
        {
            0 => Task.FromResult<StuttometerImportResult?>(null),
            1 => throw new IOException("PRIVATE_ERROR"),
            2 => throw new UnauthorizedAccessException("PRIVATE_ERROR"),
            _ => throw new System.Security.SecurityException("PRIVATE_ERROR"),
        });
        Assert.Contains("Не удалось открыть локальный отчёт", page.StuttometerReportAnnouncement);
        Assert.DoesNotContain("PRIVATE_", page.StuttometerReportAnnouncement);
        AssertIssues(host, DevUiIssueCode.StuttometerImportUnreadable);
    }

    [Fact]
    public async Task ActualFileEntryMapsMalformedUnsupportedAndMissingSyntheticFiles()
    {
        var (main, host) = Create();
        var invalid = Path.Combine(_temp.FullName, "PRIVATE_INVALID.json");
        var unsupported = Path.Combine(_temp.FullName, "PRIVATE_UNSUPPORTED.txt");
        var missing = Path.Combine(_temp.FullName, "PRIVATE_MISSING.json");
        await File.WriteAllTextAsync(invalid, "{\"reports\":[");
        await File.WriteAllTextAsync(unsupported, "{\"session_schema\":\"999\",\"reports\":[]}");
        await main.Stutter.ImportStuttometerReportAsync(() => invalid);
        await main.Stutter.ImportStuttometerReportAsync(() => unsupported);
        await main.Stutter.ImportStuttometerReportAsync(() => missing);
        Assert.DoesNotContain("PRIVATE_", main.Stutter.StuttometerReportAnnouncement);
        AssertIssues(host, DevUiIssueCode.StuttometerImportInvalidJson, DevUiIssueCode.StuttometerImportUnsupportedSchema,
            DevUiIssueCode.StuttometerImportUnreadable);
    }

    [Fact]
    public async Task ExplicitPickerCancelAndSuccessDoNotRecordOrRepeatPreviousFailure()
    {
        var (main, host) = Create();
        var page = main.Stutter;
        Task<StuttometerImportResult?> Failure(string path, CancellationToken ct) =>
            Task.FromResult<StuttometerImportResult?>(new(StuttometerImportStatus.InvalidJson));
        await page.ImportStuttometerReportAsync(() => "PRIVATE_PATH.json", Failure);
        var previous = page.StuttometerReportAnnouncement;
        await page.ImportStuttometerReportAsync(() => null, (_, _) =>
            throw new Xunit.Sdk.XunitException("Cancelled picker must not read."));
        Assert.Equal(previous, page.StuttometerReportAnnouncement);
        await page.ImportStuttometerReportAsync(() => "PRIVATE_PATH.json",
            (_, _) => Task.FromResult<StuttometerImportResult?>(new(StuttometerImportStatus.Success, new(1))));
        Assert.Equal("Отчёт прочитан.", page.StuttometerReportAnnouncement);
        AssertIssues(host, DevUiIssueCode.StuttometerImportInvalidJson);
        // A new explicit failure counts once (the bounded ledger suppresses another immediate file).
        await page.ImportStuttometerReportAsync(() => "PRIVATE_PATH.json", Failure);
        AssertIssues(host, DevUiIssueCode.StuttometerImportInvalidJson, DevUiIssueCode.StuttometerImportInvalidJson);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CancelledOrStaleLateFailureDoesNotRecordOrAdmitAnotherPicker(bool leavePage, bool throwLate)
    {
        var (main, host) = Create();
        var page = main.Stutter;
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = page.ImportStuttometerReportAsync(() => "PRIVATE_PATH.json", async (_, ct) =>
        {
            started.SetResult(ct);
            await release.Task.WaitAsync(Deadline); // intentionally late reader
            if (throwLate) throw new IOException("PRIVATE_ERROR");
            return new(StuttometerImportStatus.SourceChanged);
        });
        try
        {
            var token = await started.Task.WaitAsync(Deadline);
            await page.ImportStuttometerReportAsync(() => throw new Xunit.Sdk.XunitException("Overlapping picker."));
            if (leavePage)
            {
                main.Navigate(main.Home);
                main.Navigate(page);
            }
            else page.CancelStuttometerImportCommand.Execute(null);
            Assert.True(token.IsCancellationRequested);
            AssertIssues(host);
        }
        finally
        {
            release.TrySetResult();
            await operation.WaitAsync(Deadline);
        }
        Assert.Equal(leavePage ? "Отчёт не выбран." : "Чтение отчёта отменено.", page.StuttometerReportAnnouncement);
        AssertIssues(host);
        Assert.False(page.IsImportingStuttometer);
        Assert.True(page.CanImportStuttometerReport);
        Assert.Null(main.Session);
    }

    [Fact]
    public async Task LossOfOwnerDuringTerminalFeedbackAlsoSuppressesReceipt()
    {
        var (main, host) = Create();
        var page = main.Stutter;
        page.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(page.StuttometerReportAnnouncement)
                && page.StuttometerReportAnnouncement.Contains("повреждённый или неполный JSON", StringComparison.Ordinal))
                main.Navigate(main.Home);
        };
        await page.ImportStuttometerReportAsync(() => "PRIVATE_PATH.json",
            (_, _) => Task.FromResult<StuttometerImportResult?>(new(StuttometerImportStatus.InvalidJson)));
        Assert.Same(main.Home, main.CurrentPage);
        AssertIssues(host);
    }

    public void Dispose() => _temp.Delete(recursive: true);
}
