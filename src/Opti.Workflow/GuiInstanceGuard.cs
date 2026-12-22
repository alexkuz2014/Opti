using System.Security.Cryptography;
using System.Text;

namespace Opti.Workflow;

/// <summary>One normal GUI per Opti data directory and desktop session. No data-directory writes.</summary>
public sealed class GuiInstanceGuard : IDisposable
{
    private readonly Mutex _handle;

    private GuiInstanceGuard(Mutex handle) => _handle = handle;

    public static GuiInstanceGuard? TryOpen(string dataDirectory)
    {
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
        bool windows = OperatingSystem.IsWindows();
        if (windows) path = path.ToUpperInvariant();
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
        var handle = new Mutex(initiallyOwned: false, name: (windows ? @"Local\" : "") + "Opti.Gui." + key,
            createdNew: out bool first);
        // Keep only the creating handle. No thread ownership or blocking wait is needed.
        if (first) return new GuiInstanceGuard(handle);
        handle.Dispose();
        return null;
    }

    public void Dispose() => _handle.Dispose();
}
