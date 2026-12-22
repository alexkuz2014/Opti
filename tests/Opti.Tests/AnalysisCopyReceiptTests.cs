using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Fixes.Services;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Measuring;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class AnalysisCopyReceiptTests
{
    private const string Private = "private-summary-fixture";
    private readonly ViewModelTests.FakeServices _fake = new(
        Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), "desktop-rtx", _ => 8);

    private sealed class CopyService(ViewModelTests.FakeServices fake) : IAppServices
    {
        public int Calls { get; private set; }
        public string? Accepted { get; private set; }
        public Exception? Failure { get; set; }

        public void CopyText(string text)
        {
            Calls++;
            if (Failure is not null) throw Failure;
            Accepted = text;
        }

        public TuneWorkflow Workflow => fake.Workflow;
        public OptiSettings Settings => fake.Settings;
        public IChangeJournal Journal => fake.Journal;
        public TweakService Tweaks => fake.Tweaks;
        public string AppVersion => fake.AppVersion;
        public string ReportsDir => fake.ReportsDir;
        public string DataDir => fake.DataDir;
        public string ResumeExePath => fake.ResumeExePath;
        public string? StartupNotice => null;
        public Task<AnalysisResult> AnalyzeAsync(IProgress<string> progress, CancellationToken ct) => throw new NotSupportedException();
        public bool IsModeAvailable(MeasureMode mode) => false;
        public IMeasureRunner CreateRunner(MeasureMode mode) => throw new NotSupportedException();
        public void RestartComputer() => throw new NotSupportedException();
        public void OpenPath(string pathOrUrl) => fake.OpenPath(pathOrUrl);
        public Task<bool> ConfirmAsync(string title, string message) => throw new NotSupportedException();
        public Task<UpdateInfo?> CheckForUpdatesAsync() => throw new NotSupportedException();
        public IReadOnlyList<Opti.Workflow.Cleanup.ICleanupTarget> CleanupTargets() => [];
    }

    private MainViewModel Show(IAppServices services)
    {
        _fake.Profile.Label = Private;
        _fake.Profile.CollectorErrors.Add(Private);
        var session = new TuneSession
        {
            Id = Private, Profile = _fake.Profile, Notes = [Private],
            Findings = [new Finding { Id = "REVIEW", Severity = Severity.Important, Title = Private, Explanation = Private }],
        };
        var main = new MainViewModel(services) { Session = session };
        main.Navigate(main.Analysis);
        Assert.True(main.Analysis.CopyCardCommand.CanExecute(null));
        return main;
    }

    private static void AssertUnconfirmed(MainViewModel main)
    {
        Assert.Equal(Palette.Bad, main.ToastColor);
        Assert.Contains("Копирование сводки не подтверждено", main.Toast);
        Assert.Contains("Не вставляйте", main.Toast);
        Assert.DoesNotContain("скопирована", main.Toast);
        Assert.DoesNotContain(Private, main.Toast);
    }

    [Fact]
    public void MissingPlatformImplementationCannotAcknowledgeACopy()
    {
        var main = Show(_fake);
        main.Analysis.CopyCardCommand.Execute(null);
        AssertUnconfirmed(main);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailedNextAttemptReplacesEarlierSuccessWithoutRetryOrRawErrors(bool busy)
    {
        var sink = new CopyService(_fake);
        var main = Show(sink);
        main.Analysis.CopyCardCommand.Execute(null);
        Assert.Contains("Сводка скопирована", main.Toast);
        sink.Failure = busy ? new System.Runtime.InteropServices.ExternalException(Private)
            : new UnauthorizedAccessException(Private);

        main.Analysis.CopyCardCommand.Execute(null);

        AssertUnconfirmed(main);
        Assert.Equal(2, sink.Calls);
        Assert.Empty(_fake.Opened);
    }

    [Fact]
    public void AcceptedWriteContainsOnlyTheShortCard()
    {
        var sink = new CopyService(_fake);
        var main = Show(sink);
        main.Analysis.CopyCardCommand.Execute(null);

        Assert.Equal(1, sink.Calls);
        Assert.Contains("карточка ПК", sink.Accepted);
        Assert.Contains("важных 1", sink.Accepted);
        Assert.DoesNotContain(Private, sink.Accepted);
        Assert.Equal(Palette.Accent, main.ToastColor);
        Assert.Contains("Сводка скопирована", main.Toast);
        Assert.Contains("перед отправкой", main.Toast);
        Assert.Empty(_fake.Opened);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StaleSessionOrHiddenPageCannotReplaceTheClipboard(bool replace)
    {
        var sink = new CopyService(_fake);
        var main = Show(sink);
        if (replace) main.Session = new TuneSession { Profile = _fake.Profile };
        else main.Navigate(main.Home);

        Assert.False(main.Analysis.CopyCardCommand.CanExecute(null));
        main.Analysis.CopyCardCommand.Execute(null);
        Assert.Equal(0, sink.Calls);
        Assert.Null(main.Toast);
    }
}
