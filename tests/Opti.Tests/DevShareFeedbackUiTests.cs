using Opti.Workflow.Dev;

namespace Opti.Tests;

/// <summary>Receipt-driven display, no real device or WPF execution.</summary>
public sealed class DevShareFeedbackUiTests
{
    [Fact]
    public void ConfirmedFileNameIsDistinctFromPreparedAndUncertainReports()
    {
        var saved=DevShareReportPresentation.From(new(DevShareReportSaveStatus.Saved,3),true);
        Assert.Contains("сохранён",saved.Headline);
        Assert.Contains("report-03.json",saved.Detail);
        Assert.Contains("на момент открытия",saved.PreviewLabel);
        var uncertain=DevShareReportPresentation.From(new(DevShareReportSaveStatus.Incomplete) { DestinationIssue=DevShareDestinationIssue.PublicationChanged },true);
        Assert.Contains("не подтверждено",uncertain.Headline);
        Assert.Contains("не подтверждено",uncertain.PreviewLabel);
        Assert.Contains("ничего не удалялось автоматически",uncertain.Detail);
        Assert.DoesNotContain("report-03.json",uncertain.Detail);
    }

    [Theory]
    [InlineData(DevShareDestinationIssue.AccessDenied,"отказала в доступе")]
    [InlineData(DevShareDestinationIssue.ReportFolderMissing,"При следующей записи")]
    [InlineData(DevShareDestinationIssue.ReportFolderOccupied,"занято файлом")]
    [InlineData(DevShareDestinationIssue.ReparseOrSpecialEntry,"обычную локальную папку")]
    public void DestinationProblemOffersTheActualNextStepWithoutFallback(DevShareDestinationIssue issue,string expected)
    {
        var result=DevShareReportPresentation.From(new(DevShareReportSaveStatus.InvalidDestination) { DestinationIssue=issue },true);
        Assert.Equal("Снимок не сохранён",result.Headline);
        Assert.Contains(expected,result.Detail);
        Assert.Contains("Другая папка не используется",result.Detail);
        Assert.Contains("не подтверждено",result.PreviewLabel);
    }

    [Fact]
    public void CapacityAndEmptyDoNotClaimNewFileOrSuggestAutomaticDeletion()
    {
        var full=DevShareReportPresentation.From(new(DevShareReportSaveStatus.CapacityReached),true);
        Assert.Contains("16 мест",full.Headline);
        Assert.Contains("проверенные снимки",full.Detail);
        Assert.Contains("ничего не удаляет автоматически",full.Detail);
        Assert.Contains("не подтверждено",full.PreviewLabel);
        var empty=DevShareReportPresentation.From(null,false);
        Assert.Contains("Нет подтверждения",empty.Headline);
        Assert.Contains("не запускает сбор",empty.PreviewLabel);
    }

    [Fact]
    public void ModalKeepsActionsOutsideScrollAndRaisesOnlyFixedLocalFeedback()
    {
        string? source=null;
        for(var dir=new DirectoryInfo(AppContext.BaseDirectory);dir is not null;dir=dir.Parent)
        {
            var path=Path.Combine(dir.FullName,"src","Opti.App","MainWindow.DevShare.cs");
            if(File.Exists(path)) { source=File.ReadAllText(path);break; }
        }
        Assert.NotNull(source);
        var modal=source[source.IndexOf("internal sealed class DevSharePreviewWindow",StringComparison.Ordinal)..];
        Assert.Contains("KeyboardNavigationMode.Cycle",modal);
        Assert.Contains("Content = body",modal);
        Assert.Contains("Grid.SetRow(footer, 1)",modal);
        Assert.Contains("IsExpanded = false",modal);
        Assert.Contains("IsReadOnly = true",modal);
        Assert.Contains("IsCancel = true",modal);
        Assert.Contains("Keyboard.Focus(open.IsEnabled ? open : close)",modal);
        Assert.Contains("AutomationEvents.LiveRegionChanged",modal);
        Assert.Contains("_session.InspectFolder()",modal);
        Assert.DoesNotContain("SavePortableSnapshot",modal);
        Assert.DoesNotContain("Exception.Message",modal);
        Assert.DoesNotContain("File.Read",modal);
    }
}
