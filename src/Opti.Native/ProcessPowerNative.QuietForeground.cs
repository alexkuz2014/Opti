using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Opti.Native;

/// <summary>Transient local category only; OtherObserved means no known-game name match,
/// not that games are absent/background or that a user is idle.</summary>
public enum QuietForegroundState { Unknown, RecognizedGame, OtherObserved }

public static partial class ProcessPowerNative
{
    /// <summary>Read only one actual foreground window and its same-held limited-query process.
    /// No enumeration, input hook, path export, process write or focus change.</summary>
    public static QuietForegroundState ReadQuietForeground(Func<string,bool> isKnownGame)
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive) return QuietForegroundState.Unknown;
        var window = GetForegroundWindow();
        if (window == 0 || !TryWindowOwner(window,out int pid) || !IsTopLevelVisible(window))
            return QuietForegroundState.Unknown;
        using var process = OpenFocusProcess(QueryLimited | Synchronize,false,pid);
        if (Lifecycle(process) != true || GetProcessId(process) != pid ||
            !GetProcessTimes(process,out long born,out _,out _,out _) || born <= 0)
            return QuietForegroundState.Unknown;
        var image = new StringBuilder(4096);
        uint count = (uint)image.Capacity;
        if (!QueryQuietForegroundImage(process,0,image,ref count) || count == 0 || count >= image.Capacity)
            return QuietForegroundState.Unknown;
        string path = image.ToString();
        if (path.Length != count) return QuietForegroundState.Unknown;
        string name = System.IO.Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(name) || name.Length > 256 || name.Any(char.IsControl) ||
            GetForegroundWindow() != window || !TryWindowOwner(window,out int current) || current != pid ||
            !GetProcessTimes(process,out long verified,out _,out _,out _) || verified != born || Lifecycle(process) != true)
            return QuietForegroundState.Unknown;
        return isKnownGame(name) ? QuietForegroundState.RecognizedGame : QuietForegroundState.OtherObserved;
    }

    [DllImport("kernel32.dll", EntryPoint="QueryFullProcessImageNameW", ExactSpelling=true, CharSet=CharSet.Unicode, SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryQuietForegroundImage(SafeProcessHandle process,uint flags,StringBuilder name,ref uint length);
}
