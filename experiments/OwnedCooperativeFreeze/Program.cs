using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Reflection;

// Deliberately standalone fixture. No Windows/native setter, enumeration, process ID selection,
// thread suspension, working-set trim, paging, external app or persistent state.
internal static class Program
{
    private static readonly TimeSpan Limit=TimeSpan.FromSeconds(15);
    private static readonly CultureInfo Inv=CultureInfo.InvariantCulture;
    private enum ResumeReason { User, Deadline, ControllerClosed, InvalidCommand }
    private sealed class Work
    {
        private byte[]? _rebuildableCache;
        public int Progress { get; private set; }
        public uint Checksum { get; private set; }=2166136261;
        public bool CacheReleased => _rebuildableCache is null;
        public void RebuildCache()
        {
            _rebuildableCache=new byte[16*1024*1024];
            for(int i=0;i<_rebuildableCache.Length;i+=4096) _rebuildableCache[i]=(byte)(i>>12);
        }
        public void Step()
        {
            if (_rebuildableCache is null) RebuildCache();
            Progress++;
            Checksum=unchecked((Checksum^(uint)(Progress+_rebuildableCache![0]))*16777619);
        }
        public void ReleaseRebuildableCache()=>_rebuildableCache=null;
    }
    private sealed class CooperativeState(string nonce)
    {
        private int _expected=1, _checkpointProgress;
        private uint _checkpointChecksum;
        private bool _used, _resumeProofPending;
        private long _deadline;
        public Work Work { get; }=new();
        public bool Paused { get; private set; }
        public bool InputRetired { get; private set; }
        public string? Handle(string? command,long now)
        {
            // EOF retires commands. The worker resumes itself, not a controller setter.
            if (InputRetired) return null;
            if (command is null)
            {
                InputRetired=true;
                return Resume(ResumeReason.ControllerClosed);
            }
            var parts=command.Split(' ',StringSplitOptions.None);
            if (parts.Length<3 || parts[1]!=nonce ||
                !int.TryParse(parts[2],NumberStyles.None,Inv,out int sequence) || sequence!=_expected)
                return RetireInvalid();
            _expected++;
            switch(parts[0])
            {
                case "FREEZE" when parts.Length==4 && !_used && !Paused &&
                    int.TryParse(parts[3],NumberStyles.None,Inv,out int ms) && ms is >=500 and <=3000:
                    _used=true;
                    _checkpointProgress=Work.Progress;
                    _checkpointChecksum=Work.Checksum;
                    // Only this worker's reconstructible cache. No user data, no forced GC.
                    Work.ReleaseRebuildableCache();
                    _deadline=checked(now+(long)(Stopwatch.Frequency*(ms/1000d)));
                    Paused=true;
                    return FormattableString.Invariant($"PAUSED {Work.Progress} {Work.Checksum} cacheReleased=1");
                case "STATUS" when parts.Length==3 && Paused:
                    return FormattableString.Invariant($"STILL_PAUSED {Work.Progress} {Work.Checksum}");
                case "RESUME" when parts.Length==3 && Paused:
                    return Resume(ResumeReason.User);
                case "DONE" when parts.Length==3 && !Paused:
                    InputRetired=true;
                    return null;
                default: return RetireInvalid();
            }
        }
        private string? RetireInvalid()
        {
            InputRetired=true;
            return Resume(ResumeReason.InvalidCommand);
        }
        public string? Tick(long now)
        {
            if (Paused)
            {
                if(now<_deadline)return null;
                return Resume(ResumeReason.Deadline);
            }
            Work.Step();
            if(!_resumeProofPending)return null;
            _resumeProofPending=false;
            return FormattableString.Invariant($"PROGRESS {Work.Progress} {Work.Checksum} cacheRebuilt=1");
        }
        private string? Resume(ResumeReason reason)
        {
            if (!Paused) return null;
            if(Work.Progress!=_checkpointProgress || Work.Checksum!=_checkpointChecksum || !Work.CacheReleased)
                throw new InvalidOperationException("Checkpoint invariant");
            Paused=false;
            _resumeProofPending=true;
            return FormattableString.Invariant($"RESUMED {reason} {Work.Progress} {Work.Checksum}");
        }
    }

    // Character limit is enforced before allocation of a full command. Non-ASCII, CR other
    // than final CRLF, and overlong input retire command authority, never extend the pause.
    private static async Task<string?> ReadBoundedAsync(TextReader reader,CancellationToken token)
    {
        var buffer=new char[128]; int count=0;
        var one=new char[1];
        while(true)
        {
            int read=await reader.ReadAsync(one.AsMemory(),token);
            if(read==0)return count==0 ? null : "INVALID";
            char c=one[0];
            if(c=='\n')return new string(buffer,0,count>0 && buffer[count-1]=='\r' ? count-1:count);
            if((c<32 && c!='\r') || c>126 || count==buffer.Length)return "INVALID";
            buffer[count++]=c;
        }
    }

    private static async Task<int> ChildAsync(string nonce)
    {
        using var limit=new CancellationTokenSource(Limit);
        try
        {
            var state=new CooperativeState(nonce);
            state.Work.RebuildCache();
            for(int i=0;i<8;i++){state.Work.Step();await Task.Delay(10,limit.Token);}
            Console.WriteLine("READY");
            // Console.In can expose a synchronized blocking TextReader. Keep the sole
            // input task off the cooperative worker and never wait for it in the timer path.
            Task<string?> StartRead()=>Task.Run(()=>ReadBoundedAsync(Console.In,limit.Token),CancellationToken.None);
            Task<string?>? pending=StartRead();
            int afterClose=0;
            while(!limit.IsCancellationRequested)
            {
                if (state.Tick(Stopwatch.GetTimestamp()) is { } tick) Console.WriteLine(tick);
                if (pending is { IsCompleted:true })
                {
                    string? command;
                    try { command=await pending; }
                    catch(IOException){command=null;}
                    var response=state.Handle(command,Stopwatch.GetTimestamp());
                    if(response is not null)Console.WriteLine(response);
                    pending=state.InputRetired ? null : StartRead();
                }
                if(state.InputRetired && !state.Paused && ++afterClose>=8)
                { Console.WriteLine("DONE");return 0; }
                await Task.Delay(10,limit.Token);
            }
            return 1;
        }
        catch(OperationCanceledException){return 1;}
        catch(Exception){Console.WriteLine("CHILD_FAILURE");return 1;}
    }

    // No target PID or process name is accepted. Launch only the same exact fixture assembly.
    private static Process Start(params string[] args)
    {
        var host=Environment.ProcessPath??throw new InvalidOperationException();
        var psi=new ProcessStartInfo(host){UseShellExecute=false,RedirectStandardInput=true,
            RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true};
        // Fixture is compiled as a framework-dependent .dll and invoked by the exact host.
        psi.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        foreach(var arg in args)psi.ArgumentList.Add(arg);
        return Process.Start(psi)??throw new InvalidOperationException();
    }

    private static async Task<string> Line(Process child,string prefix)
    {
        string? line=await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
        if(line is null || !line.StartsWith(prefix,StringComparison.Ordinal))
        {
            if(line?.StartsWith("CHILD_FAILURE ",StringComparison.Ordinal)==true)Console.WriteLine(line);
            else Console.WriteLine("UNEXPECTED_FIXED_RECEIPT "+(line is null?"EOF":"Other"));
            throw new InvalidOperationException("Unexpected fixed receipt");
        }
        return line;
    }
    private static void Equal(bool valid){if(!valid)throw new InvalidOperationException("Fixture invariant");}
    private static (int progress,uint sum) Checkpoint(string line,int index)
    {
        var parts=line.Split(' ');
        return (int.Parse(parts[index],Inv),uint.Parse(parts[index+1],Inv));
    }
    private static async Task Finish(Process child)
    {
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Equal(child.ExitCode==0);
        // No child error text is emitted or retained in the receipt.
        Equal((await child.StandardError.ReadToEndAsync()).Length==0);
    }
    private static async Task Send(Process p,string line)
    { await p.StandardInput.WriteLineAsync(line);await p.StandardInput.FlushAsync(); }

    private static async Task NormalAsync(string scenario)
    {
        string nonce=Guid.NewGuid().ToString("N");
        using var child=Start("--owned-child",nonce);
        await Line(child,"READY");
        // Pre-freeze snapshot of this exact created fixture Process object. Linux values are
        // observational and not Windows private commit, VRAM or proof of reclaim.
        child.Refresh();long beforeWs=child.WorkingSet64;
        long beforePrivate=child.PrivateMemorySize64;
        var beforeCpu=child.TotalProcessorTime;
        await Send(child,$"FREEZE {nonce} 1 {(scenario=="deadline"?700:2500)}");
        var checkpoint=Checkpoint(await Line(child,"PAUSED "),1);
        await Task.Delay(150);
        await Send(child,$"STATUS {nonce} 2");
        Equal(Checkpoint(await Line(child,"STILL_PAUSED "),1)==checkpoint);
        child.Refresh();long pausedWs=child.WorkingSet64;
        long pausedPrivate=child.PrivateMemorySize64;
        var pausedCpu=child.TotalProcessorTime;
        string reason;
        if(scenario=="resume"){await Send(child,$"RESUME {nonce} 3");reason="User";}
        else if(scenario=="replay"){await Send(child,$"FREEZE {nonce} 1 3000");reason="InvalidCommand";}
        else if(scenario=="nonce"){await Send(child,$"RESUME {Guid.NewGuid():N} 3");reason="InvalidCommand";}
        else if(scenario=="eof"){child.StandardInput.Close();reason="ControllerClosed";}
        else reason="Deadline";
        var resumed=await Line(child,"RESUMED "+reason+" ");
        Equal(Checkpoint(resumed,2)==checkpoint);
        var progress=Checkpoint(await Line(child,"PROGRESS "),1);
        Equal(progress.progress==checkpoint.progress+1 && progress.sum!=checkpoint.sum);
        if(scenario is "resume") await Send(child,$"DONE {nonce} 4");
        else if(scenario is "deadline") await Send(child,$"DONE {nonce} 3");
        await Line(child,"DONE");
        await Finish(child);
        if(scenario=="resume")
        {
            Console.WriteLine(FormattableString.Invariant($"OWNED_READONLY_MEMORY beforeWorkingSet={beforeWs} pausedWorkingSet={pausedWs} beforePrivateMemory={beforePrivate} pausedPrivateMemory={pausedPrivate} cpuDeltaMs={(pausedCpu-beforeCpu).TotalMilliseconds:0.0}"));
        }
        Console.WriteLine("PASS "+scenario);
    }

    private static async Task RejectBeforePauseAsync(bool wrongNonce)
    {
        string nonce=Guid.NewGuid().ToString("N");
        using var child=Start("--owned-child",nonce);
        await Line(child,"READY");
        await Send(child,wrongNonce ? $"FREEZE {Guid.NewGuid():N} 1 2000" : $"FREEZE {nonce} 1 3001");
        await Line(child,"DONE");
        await Finish(child);
        Console.WriteLine(wrongNonce?"PASS reject-initial-nonce":"PASS reject-duration");
    }

    private static async Task<int> DepartingControllerAsync(string nonce,string commandHandle,string ackHandle)
    {
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var command=new AnonymousPipeClientStream(PipeDirection.Out,commandHandle);
        using var ack=new AnonymousPipeClientStream(PipeDirection.In,ackHandle);
        using var reader=new StreamReader(ack,leaveOpen:true);
        using var writer=new StreamWriter(command,leaveOpen:true){AutoFlush=true};
        await writer.WriteLineAsync($"FREEZE {nonce} 1 3000");
        Equal(await ReadBoundedAsync(reader,limit.Token)=="PAUSED");
        // Actual process exit bypasses using/finally disposal; OS closes inherited handles.
        // This is an owned synthetic controller only, not a crash or thread/foreign kill.
        Environment.Exit(0);
        return 1;
    }
    private static async Task ControllerDepartureAsync()
    {
        // Role reversal for the portable exit witness: this independently alive fixture
        // process owns the cooperative worker; a separate child is the controller.
        // Two inherited local anonymous pipes, never a socket, hostname or global name.
        string nonce=Guid.NewGuid().ToString("N");
        using var input=new AnonymousPipeServerStream(PipeDirection.In,HandleInheritability.Inheritable);
        using var output=new AnonymousPipeServerStream(PipeDirection.Out,HandleInheritability.Inheritable);
        using var controller=Start("--departing-controller",nonce,input.GetClientHandleAsString(),output.GetClientHandleAsString());
        input.DisposeLocalCopyOfClientHandle();
        output.DisposeLocalCopyOfClientHandle();
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var reader=new StreamReader(input,leaveOpen:true);
        using var writer=new StreamWriter(output,leaveOpen:true){AutoFlush=true};
        var state=new CooperativeState(nonce);
        state.Work.RebuildCache();state.Work.Step();
        string phase="Receive";
        try
        {
            // Reads from the anonymous controller pipe can be blocking on some platforms;
            // the independent timer loop never blocks waiting for the controller.
            Task<string?> pending=Task.Run(()=>ReadBoundedAsync(reader,limit.Token),CancellationToken.None);
            while(!pending.IsCompleted){state.Tick(Stopwatch.GetTimestamp());await Task.Delay(10,limit.Token);}
            var paused=state.Handle(await pending,Stopwatch.GetTimestamp());
            Equal(paused is not null && paused.StartsWith("PAUSED ",StringComparison.Ordinal));
            var checkpoint=Checkpoint(paused!,1);
            phase="Ack";
            await writer.WriteLineAsync("PAUSED");
            pending=Task.Run(()=>ReadBoundedAsync(reader,limit.Token),CancellationToken.None);
            phase="ExitAndResume";
            string? resumed=null;
            while(!pending.IsCompleted)
            {
                if(state.Tick(Stopwatch.GetTimestamp()) is { } tick) { resumed=tick;break; }
                await Task.Delay(10,limit.Token);
            }
            // Controller departure must win before deadline; otherwise this is not exit recovery.
            Equal(resumed is null && pending.IsCompleted && await pending is null);
            // Do not attribute a late EOF to controller recovery if the lease already expired.
            Equal(state.Tick(Stopwatch.GetTimestamp()) is null && state.Paused);
            resumed=state.Handle(null,Stopwatch.GetTimestamp());
            Equal(resumed is not null && resumed.StartsWith("RESUMED ControllerClosed ",StringComparison.Ordinal));
            Equal(Checkpoint(resumed!,2)==checkpoint);
            phase="ActualExit";
            await Finish(controller);
            phase="Progress";
            var progress=state.Tick(Stopwatch.GetTimestamp());
            Equal(progress is not null && progress.StartsWith("PROGRESS ",StringComparison.Ordinal));
            var next=Checkpoint(progress!,1);
            Equal(next.progress==checkpoint.progress+1 && next.sum!=checkpoint.sum);
        }
        catch { Console.WriteLine("CONTROLLER_DEPARTURE_FAILURE "+phase);throw; }
        Console.WriteLine("PASS actual-controller-exit");
    }
    public static async Task<int> Main(string[] args)
    {
        try
        {
            if(args is ["--owned-child",var childNonce] && Guid.TryParseExact(childNonce,"N",out _))
                return await ChildAsync(childNonce);
            if(args is ["--departing-controller",var controllerNonce,var writeHandle,var readHandle] &&
                Guid.TryParseExact(controllerNonce,"N",out _) && long.TryParse(writeHandle,NumberStyles.None,Inv,out long w) &&
                long.TryParse(readHandle,NumberStyles.None,Inv,out long r) && w>0 && r>0 && w!=r)
                return await DepartingControllerAsync(controllerNonce,writeHandle,readHandle);
            if(args is not ["--synthetic-owned-fixture-only"])return 2;
            foreach(var scenario in new[]{"resume","deadline","replay","nonce","eof"})await NormalAsync(scenario);
            await RejectBeforePauseAsync(true);
            await RejectBeforePauseAsync(false);
            await ControllerDepartureAsync();
            Console.WriteLine("OPTI_COOPERATIVE_FREEZE_OWNED_PORTABLE=PASS");
            return 0;
        }
        catch(Exception){Console.WriteLine("OPTI_COOPERATIVE_FREEZE_OWNED_PORTABLE=FAIL");return 1;}
    }
}
