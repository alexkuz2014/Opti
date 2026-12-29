using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace Opti.Workflow.Monitoring;

/// <summary>Source-only metadata probe for one fixed HKCU key and exact lexical executable value name.
/// No value contents, registry enumeration, write/create/delete or launch. No production caller yet;
/// the future caller must obtain explicit current local selection and run off the UI thread, retain
/// read custody through real completion, and never treat these separate reads as atomic.
/// This source does not prove file identity or the Windows graphics UI's effective preference.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsGpuPreferencePresenceSource : IGpuPreferencePresenceSource
{
    private const string GraphicsKey = @"Software\Microsoft\DirectX\UserGpuPreferences";
    private const int QueryValue = 0x0001, Wow64Key64 = 0x0100;
    private const int Success = 0;

    public GpuPreferencePresence ReadPresence(string executable)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ||
            RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            !SingleGameGpuPreferenceReview.LexicalAbsolute(executable, true))
            return GpuPreferencePresence.Unavailable;
        try
        {
            // Match the existing desktop backend's current-user 64-bit registry view.
            // Do not bind a service/impersonated user's potentially different HKCU.
            using var impersonating = WindowsIdentity.GetCurrent(ifImpersonating: true);
            using var identity = WindowsIdentity.GetCurrent();
            if (impersonating is not null || identity.IsSystem || identity.IsAnonymous || !Environment.UserInteractive)
                return GpuPreferencePresence.Unavailable;
            using var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            int opened = RegOpenKeyExW(root.Handle, GraphicsKey, 0, QueryValue | Wow64Key64, out var key);
            using (key)
            {
                if (opened != Success) return GpuPreferencePresenceStatus.FromOpenFailure(opened);
                if (key is null || key.IsInvalid) return GpuPreferencePresence.Unavailable;
                uint size = 0;
                // lpData=NULL, lpcbData non-null requests length only; lpType is
                // optional and null. Even REG_NONE or unsupported kinds that
                // GetValue could hide return success if the named value exists.
                int status = RegQueryValueExW(key, executable, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref size);
                return GpuPreferencePresenceStatus.FromQueryStatus(status);
            }
        }
        catch (Exception) { return GpuPreferencePresence.Unavailable; }
    }

    [DllImport("advapi32.dll", EntryPoint = "RegOpenKeyExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegOpenKeyExW(SafeRegistryHandle key, string subKey, uint options, int access,
        out SafeRegistryHandle result);

    [DllImport("advapi32.dll", EntryPoint = "RegQueryValueExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegQueryValueExW(SafeRegistryHandle key, string valueName,
        IntPtr reserved, IntPtr type, IntPtr data, ref uint size);
}

internal static class GpuPreferencePresenceStatus
{
    internal static GpuPreferencePresence FromQueryStatus(int status) => status switch
    {
        0 => GpuPreferencePresence.Present,
        2 => GpuPreferencePresence.Missing,
        _ => GpuPreferencePresence.Unavailable,
    };
    internal static GpuPreferencePresence FromOpenFailure(int status) => status == 2
        ? GpuPreferencePresence.Missing : GpuPreferencePresence.Unavailable;
}
