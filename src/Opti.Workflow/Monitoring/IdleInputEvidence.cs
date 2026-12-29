using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Opti.Workflow.Monitoring;

// Windows last-input indication for this local session only; no human-presence or process inference.
internal enum IdleInputReading { Unknown, Active, Idle }

internal sealed class IdleInputTracker
{
    internal const ulong IdleThresholdMs=120_000, Wrap=1UL<<32;
    private ulong? _lastPoll,_lastAbsoluteInput;
    private uint? _lastInput;
    internal void Reset()=> (_lastPoll,_lastAbsoluteInput,_lastInput)=(null,null,null);

    internal IdleInputReading Observe(bool localSession,ulong before,ulong after,uint input)
    {
        if(!localSession||after<before||after-before>1000||_lastPoll is ulong prior&&before<prior)
        { Reset();return IdleInputReading.Unknown; }
        // Unanchored DWORD after rollover is ambiguous. A later changed input tick must map
        // inside our independently observed interval; nonmonotonic or synthetic timestamps can
        // otherwise masquerade as an idle duration. Long observation gaps discard the anchor.
        if(_lastPoll is ulong previous&&after-previous>15_000)Reset();
        ulong? absolute=null;
        if(_lastPoll is ulong oldPoll && _lastInput is uint oldInput)
        {
            if(input==oldInput)absolute=_lastAbsoluteInput;
            else
            {
                ulong delta=unchecked((uint)after-input);
                if(delta<=after&&after-delta>=oldPoll)
                    absolute=after-delta;
            }
        }
        else if(after<Wrap&&input<=after)absolute=input;
        _lastPoll=after;_lastInput=input;_lastAbsoluteInput=absolute;
        if(absolute is not ulong at||at>after)return IdleInputReading.Unknown;
        // A sample exactly on the threshold is not proof of continuous inactivity.
        return after-at>=IdleThresholdMs?IdleInputReading.Idle:IdleInputReading.Active;
    }
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsIdleInputProbe
{
    private readonly IdleInputTracker _tracker=new();

    internal IdleInputReading Read()
    {
        try
        {
            // GetLastInputInfo is session-specific, not system-wide. Restrict the optional read
            // to our own currently attached physical console session; no remote/session enumeration.
            // https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getlastinputinfo
            // https://learn.microsoft.com/en-us/windows/desktop/api/winbase/nf-winbase-wtsgetactiveconsolesessionid
            if(!Environment.UserInteractive||!ProcessIdToSessionId((uint)Environment.ProcessId,out uint session)||
                session==0||session==uint.MaxValue||WTSGetActiveConsoleSessionId()!=session)
            { _tracker.Reset();return IdleInputReading.Unknown; }
            ulong before=GetTickCount64();
            var info=new LastInputInfo{Size=(uint)Marshal.SizeOf<LastInputInfo>()};
            bool ok=GetLastInputInfo(ref info);
            ulong after=GetTickCount64();
            return _tracker.Observe(ok&&WTSGetActiveConsoleSessionId()==session,before,after,info.Tick);
        }
        catch(Exception) { _tracker.Reset();return IdleInputReading.Unknown; }
    }

    [StructLayout(LayoutKind.Sequential)] private struct LastInputInfo { internal uint Size,Tick; }
    [DllImport("kernel32.dll")] [return:MarshalAs(UnmanagedType.Bool)] private static extern bool ProcessIdToSessionId(uint pid,out uint session);
    [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("kernel32.dll")] private static extern ulong GetTickCount64();
    [DllImport("user32.dll")] [return:MarshalAs(UnmanagedType.Bool)] private static extern bool GetLastInputInfo(ref LastInputInfo info);
}
