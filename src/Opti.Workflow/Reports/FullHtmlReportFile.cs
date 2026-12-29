using System.Security.Cryptography;
using System.Text;

namespace Opti.Workflow.Reports;

public enum FullHtmlReportKind { Analysis, Comparison, StuttometerImport }

/// <summary>Explicit full local report publication (may include private local details). Existing
/// report names are retained; refuse unrelated paths/special entries and do not open old bytes after a write failure.</summary>
public static class FullHtmlReportFile
{
    private const int MaximumUtf8Bytes = 64 * 1024 * 1024;
    private static string Name(FullHtmlReportKind kind, string id)
    {
        if (id is not { Length: >0 and <=128 } || id is "." or ".." ||
            id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))) throw new IOException("Invalid report identity.");
        var prefix = kind switch { FullHtmlReportKind.Analysis => "analysis-", FullHtmlReportKind.Comparison => "report-", FullHtmlReportKind.StuttometerImport => "stuttometer-", _ => throw new IOException("Invalid report kind.") };
        return prefix + id + ".html";
    }

    private static (FileAttributes Flags, long Bytes, DateTime Created, DateTime Written)? Snapshot(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists)
        {
            // FileInfo.Exists is false for an inaccessible file or dangling link. An observed
            // nonordinary entry must be refused; only a genuine missing result permits create-new.
            try { _ = File.GetAttributes(path); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
            throw new IOException("Report destination not confirmed.");
        }
        const FileAttributes ordinary = FileAttributes.Normal | FileAttributes.Archive | FileAttributes.NotContentIndexed;
        if ((file.Attributes & ~ordinary) != 0) throw new IOException("Report destination not ordinary.");
        return (file.Attributes, file.Length, file.CreationTimeUtc, file.LastWriteTimeUtc);
    }

    public static string Save(string reportsDirectory, FullHtmlReportKind kind, string sessionId, string html)
    {
        string name = Name(kind, sessionId);
        var root = MonitoringHtmlFile.LocalRoot(reportsDirectory);
        if (html is null || html.Length == 0 || html.Length > MaximumUtf8Bytes) throw new IOException("Invalid report size.");
        var encoding = new UTF8Encoding(false, true);
        if (encoding.GetByteCount(html) > MaximumUtf8Bytes) throw new IOException("Invalid report size.");
        var bytes = encoding.GetBytes(html);
        var expected = SHA256.HashData(bytes);
        MonitoringHtmlFile.CheckAncestors(root, requireAll: false);
        Directory.CreateDirectory(root);
        MonitoringHtmlFile.CheckAncestors(root, requireAll: true);
        var folder = new DirectoryInfo(root);
        if ((folder.Attributes & FileAttributes.ReadOnly) != 0) throw new IOException("Report folder read-only.");
        string path = Path.Combine(root,name);
        var prior = Snapshot(path);
        if (kind == FullHtmlReportKind.StuttometerImport && prior is not null) throw new IOException("Import report already exists.");
        string pending = Path.Combine(root, $".report-{Guid.NewGuid():N}.tmp");
        using var stage = new FileStream(pending, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        try
        {
            stage.Write(bytes); stage.Flush(flushToDisk: true); stage.Position = 0;
            if (stage.Length != bytes.Length || !SHA256.HashData(stage).AsSpan().SequenceEqual(expected)) throw new IOException("Report not confirmed.");
            stage.Dispose();
            MonitoringHtmlFile.CheckAncestors(root, requireAll: true);
            MonitoringHtmlFile.RequireOrdinaryFile(pending);
            if (prior is null) File.Move(pending,path,overwrite:false);
            else
            {
                if (Snapshot(path) != prior) throw new IOException("Report changed.");
                // Directory replacement permission alone is not write access to the prior report.
                using (File.Open(path, FileMode.Open, FileAccess.Write, FileShare.Read)) { }
                File.Replace(pending, path, null);
            }
            MonitoringHtmlFile.CheckAncestors(root, requireAll:true);
            MonitoringHtmlFile.RequireOrdinaryFile(path);
            using var confirmed = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            if (confirmed.Length != bytes.Length || !SHA256.HashData(confirmed).AsSpan().SequenceEqual(expected)) throw new IOException("Report changed.");
            return path;
        }
        catch
        {
            stage.Dispose();
            // Only our freshly allocated random staged name; never delete existing report on failure.
            try { if (File.Exists(pending)) { MonitoringHtmlFile.CheckAncestors(root,true); MonitoringHtmlFile.RequireOrdinaryFile(pending); File.Delete(pending); } }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    public static bool CanRequestOpen(string reportsDirectory, FullHtmlReportKind kind, string sessionId, string path)
    {
        try
        {
            var root = MonitoringHtmlFile.LocalRoot(reportsDirectory);
            var expected = Path.Combine(root, Name(kind,sessionId));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!Path.IsPathFullyQualified(path) || !string.Equals(path,Path.GetFullPath(path),comparison) || !string.Equals(path,expected,comparison)) return false;
            MonitoringHtmlFile.CheckAncestors(root,true);
            MonitoringHtmlFile.RequireOrdinaryFile(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) { return false; }
    }
}
