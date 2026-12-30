using System.Text;
using Opti.Workflow.Monitoring;
using Opti.Core.Profile;

namespace Opti.Workflow.Reports;

/// <summary>Explicit local report publication. Uses only our generated static HTML, never replaces an existing file.</summary>
public static class MonitoringHtmlFile
{
    public static string Save(string reportsDirectory, MonitoringResult observation, ReliabilityResult? reliability = null, MonitoringFindingsCounts? findings = null, ProcessMemorySnapshot? browserMemory = null, MonitoringPostActionReport? postAction = null, AdaptiveFeedbackReport? adaptive = null, BrainMonitoringReport? brain = null, TechnicalPassportInventory? inventory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reportsDirectory);
        ArgumentNullException.ThrowIfNull(observation);
        var bytes = new UTF8Encoding(false, true).GetBytes(MonitoringHtmlReport.Build(observation, reliability, findings, browserMemory: browserMemory, postAction: postAction, adaptive: adaptive, brain: brain, inventory: inventory));
        if (bytes.Length is 0 or > MonitoringHtmlReport.MaximumUtf8Bytes) throw new InvalidDataException("Invalid report size.");
        var root = LocalRoot(reportsDirectory);
        var dir = Path.Combine(root, "monitoring");
        CheckAncestors(dir, requireAll: false);
        Directory.CreateDirectory(dir);
        CheckAncestors(dir, requireAll: true);
        var id = Guid.NewGuid().ToString("N");
        var path = Path.Combine(dir, $"Opti-diagnostics-{id}.html");
        var pending = Path.Combine(dir, $".opti-diagnostics-{id}.pending");
        using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
            stream.Position = 0;
            var read = new byte[bytes.Length];
            stream.ReadExactly(read);
            if (!read.AsSpan().SequenceEqual(bytes) || stream.Length != bytes.Length) throw new IOException("Report write not confirmed.");
        }
        CheckAncestors(dir, requireAll: true);
        RequireOrdinaryFile(pending);
        File.Move(pending, path, overwrite: false); // same-directory publication, no visible partial .html
        CheckAncestors(dir, requireAll: true);
        RequireOrdinaryFile(path);
        // If a race or I/O error prevents confirmation, never open a questionable file or remove by guessed path.
        using (var confirmed = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (confirmed.Length != bytes.Length) throw new IOException("Report changed.");
            var read = new byte[bytes.Length];
            confirmed.ReadExactly(read);
            if (!read.AsSpan().SequenceEqual(bytes)) throw new IOException("Report changed.");
        }
        return path;
    }

    /// <summary>Recheck only the exact generated local monitoring HTML name before an explicit shell-open request.
    /// A successful check is not a guarantee of later browser launch, file identity, or race-proof custody.</summary>
    public static bool CanRequestOpen(string reportsDirectory, string path)
    {
        try
        {
            var dir = Path.Combine(LocalRoot(reportsDirectory), "monitoring");
            if (!Path.IsPathFullyQualified(path)) return false;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var full = Path.GetFullPath(path);
            if (!string.Equals(path, full, comparison) || !string.Equals(Path.GetDirectoryName(full), dir, comparison)) return false;
            var name = Path.GetFileName(full);
            const string prefix = "Opti-diagnostics-", suffix = ".html";
            if (!name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(suffix, StringComparison.Ordinal)
                || name.Length != prefix.Length + 32 + suffix.Length
                || !Guid.TryParseExact(name.AsSpan(prefix.Length, 32), "N", out var id)
                || name != $"{prefix}{id:N}{suffix}") return false;
            CheckAncestors(dir, requireAll: true);
            RequireOrdinaryFile(full);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

    internal static string LocalRoot(string reportsDirectory)
    {
        if (!Path.IsPathFullyQualified(reportsDirectory)) throw new IOException("Local report directory required.");
        var root = Path.GetFullPath(reportsDirectory);
        if (OperatingSystem.IsWindows())
        {
            // No UNC, extended/device namespace or alternate data stream. A fixed local drive only.
            if (root.Length < 3 || !char.IsAsciiLetter(root[0]) || root[1] != ':' || root[2] != '\\' || root[3..].Contains(':') ||
                root[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries).Any(p => p.EndsWith(' ') || p.EndsWith('.')) ||
                new DriveInfo(Path.GetPathRoot(root)!).DriveType != DriveType.Fixed) throw new IOException("Local fixed volume required.");
        }
        return root;
    }

    internal static void RequireOrdinaryFile(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device | FileAttributes.Directory)) != 0)
            throw new IOException("Report path changed.");
    }

    internal static void CheckAncestors(string path, bool requireAll)
    {
        // Inspect ancestors from root to leaf, never inspect through an already observed link.
        var parents = new Stack<DirectoryInfo>();
        for (var entry = new DirectoryInfo(path); entry is not null; entry = entry.Parent) parents.Push(entry);
        foreach (var entry in parents)
        {
            FileAttributes attrs;
            try { attrs = File.GetAttributes(entry.FullName); }
            catch (Exception ex) when (!requireAll && ex is FileNotFoundException or DirectoryNotFoundException) { return; }
            if ((attrs & FileAttributes.Directory) == 0 || (attrs & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0)
                throw new IOException("Unsafe report directory.");
        }
    }
}
