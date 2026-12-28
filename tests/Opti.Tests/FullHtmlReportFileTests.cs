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
    [Fact]
    public void ImportedReportNeverOverwritesAnExistingScopedFile()
    {
        var temp = Directory.CreateTempSubdirectory("opti-stutter-report-");
        try
        {
            string path=FullHtmlReportFile.Save(temp.FullName, FullHtmlReportKind.StuttometerImport,"one","first");
            Assert.Equal("stuttometer-one.html",Path.GetFileName(path));
            Assert.True(FullHtmlReportFile.CanRequestOpen(temp.FullName, FullHtmlReportKind.StuttometerImport,"one",path));
            Assert.False(FullHtmlReportFile.CanRequestOpen(temp.FullName, FullHtmlReportKind.Analysis,"one",path));
            Assert.Throws<IOException>(()=>FullHtmlReportFile.Save(temp.FullName,FullHtmlReportKind.StuttometerImport,"one","second"));
            Assert.Equal("first",File.ReadAllText(path));
        }
        finally { temp.Delete(true); }
    }
}
