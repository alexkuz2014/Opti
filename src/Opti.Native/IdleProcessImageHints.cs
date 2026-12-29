namespace Opti.Native;

/// <summary>Path text only, not a canonicalized filesystem identity, signer or trusted installation. No file opens.
/// Unsafe/long/ambiguous paths and names are unknown; raw paths are not retained in result objects.</summary>
internal static class IdleProcessImageHints
{
    internal static string? SafeBasename(string? name) => name is {Length:>=5 and <=64} &&
        name.EndsWith(".exe",StringComparison.OrdinalIgnoreCase) && char.IsAsciiLetterOrDigit(name[0]) &&
        !name.Contains("..",StringComparison.Ordinal) && name.All(c=>char.IsAsciiLetterOrDigit(c)||c is '.' or '-' or '_') ? name : null;

    internal static IdleProcessRoleHint Role(string? safeName)
    {
        bool Is(string expected)=>string.Equals(safeName,expected,StringComparison.OrdinalIgnoreCase);
        if(Is("chrome.exe"))return IdleProcessRoleHint.ChromeNameMatch;
        if(Is("rustdesk.exe"))return IdleProcessRoleHint.RustDeskNameMatch;
        if(Is("obs64.exe")||Is("obs32.exe"))return IdleProcessRoleHint.ObsNameMatch;
        if(Is("steam.exe")||Is("steamwebhelper.exe"))return IdleProcessRoleHint.SteamNameMatch;
        if(Is("spotify.exe"))return IdleProcessRoleHint.SpotifyNameMatch;
        if(Is("tiworker.exe")||Is("trustedinstaller.exe")||Is("mousocoreworker.exe")||Is("usoclient.exe")||Is("wuauclt.exe")||Is("dism.exe"))return IdleProcessRoleHint.WindowsMaintenanceNameMatch;
        if(Is("msmpeng.exe")||Is("nissrv.exe")||Is("securityhealthservice.exe")||Is("smartscreen.exe")||Is("mpcmdrun.exe"))return IdleProcessRoleHint.WindowsSecurityNameMatch;
        return IdleProcessRoleHint.Unknown;
    }

    internal static IdleProcessImageHint FromPath(string? path,string? windows,string? programFiles,string? programFilesX86,string? localTemp)
    {
        if(!AbsoluteShape(path))return new(null,IdleProcessPathCategory.Unknown);
        var actual=path!;
        int slash=actual.LastIndexOf('\\');
        string? name=SafeBasename(actual[(slash+1)..]);
        if(name is null)return new(null,IdleProcessPathCategory.Unknown);
        bool Under(string? root)
        {
            if(root is null)return false;
            root=root.TrimEnd('\\');
            return AbsoluteShape(root)&&actual.StartsWith(root+"\\",StringComparison.OrdinalIgnoreCase);
        }
        // If known roots overlap or are redirected into one another, refuse a category rather than imply trust.
        bool w=Under(windows), p=Under(programFiles)||Under(programFilesX86), t=Under(localTemp);
        var kind=(w?1:0)+(p?1:0)+(t?1:0)!=1?IdleProcessPathCategory.Unknown:
            w?IdleProcessPathCategory.WindowsDirectoryText:p?IdleProcessPathCategory.ProgramFilesText:IdleProcessPathCategory.UserTempText;
        return new(name,kind);
    }

    private static bool AbsoluteShape(string? value)
    {
        if(value is not {Length:>=4 and <=4096}||!char.IsAsciiLetter(value[0])||value[1]!=':'||value[2]!='\\'||
            value.Contains('/')||value.Any(char.IsControl))return false;
        // Reject device/UNC, ADS, empty, dot/traversal, trailing-dot/space, reserved path syntax.
        return value[3..].Split('\\').All(segment=>segment.Length is >=1 and <=255&&segment is not ("." or "..")&&
            !segment.EndsWith('.')&&!segment.EndsWith(' ')&&!segment.Any(c=>c is ':' or '*' or '?' or '"' or '<' or '>' or '|'));
    }
}
