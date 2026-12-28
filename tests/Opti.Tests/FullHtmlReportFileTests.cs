using Opti.Workflow.Reports;

namespace Opti.Tests;

public sealed class FullHtmlReportFileTests
{
    [Fact]
    public void ExplicitLocalReportsKeepExactScopedNamesAndRefuseWrongKindOrIdentity()
    {
        var temp = Directory.CreateTempSubdirectory("opti-full-report-");
        try
        {
            string root = Path.Combine(temp.FullName,"reports");
            string path = FullHtmlReportFile.Save(root, FullHtmlReportKind.Analysis,"a-1","<!doctype html><html></html>");
            Assert.Equal(Path.Combine(root,"analysis-a-1.html"),path);
            Assert.True(FullHtmlReportFile.CanRequestOpen(root,FullHtmlReportKind.Analysis,"a-1",path));
            Assert.False(FullHtmlReportFile.CanRequestOpen(root,FullHtmlReportKind.Comparison,"a-1",path));
            Assert.False(FullHtmlReportFile.CanRequestOpen(root,FullHtmlReportKind.Analysis,"other",path));
            Assert.Throws<IOException>(()=>FullHtmlReportFile.Save(root,FullHtmlReportKind.Analysis,"../foreign","x"));
            Assert.Throws<IOException>(()=>FullHtmlReportFile.Save(root,FullHtmlReportKind.Analysis,"x:y","x"));
            Assert.Equal(path,Assert.Single(Directory.GetFiles(root)));
        }
        finally { temp.Delete(true); }
    }
}
