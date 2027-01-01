using System.Buffers.Binary;
using Opti.Workflow.Stutter;

namespace Opti.Workflow.Reports;

public enum ExecutableRuntimeReviewStatus { Complete, Unavailable, Unsupported, Malformed, SourceChanged }
public enum ExecutableMachine { X86, X64 }

/// <summary>One selected file's native executable header and allowlisted DIRECT import descriptors only.
/// No path, raw import names, loaded module state, minimum runtime version, or DLL resolution is returned.</summary>
public sealed record ExecutableRuntimeReview(ExecutableRuntimeReviewStatus Status,
    ExecutableMachine? Machine = null, bool? HasVisualCppV14DirectImport = null);

/// <summary>Bounded static PE inspection. Never loads or executes the selected file. Based on Microsoft PE Format,
/// not a full PE loader or validation of a runnable executable: https://learn.microsoft.com/windows/win32/debug/pe-format .
/// Direct imports do not account for app-local DLLs, delay loads, API sets, SxS, or transitive/dynamic dependencies.</summary>
public static class GameExecutableRuntimeReview
{
    private const int MaxHeaderOffset = 1024 * 1024, MaxSections = 96, MaxOptionalHeader = 512,
        MaxDirectoryBytes = 1024 * 1024, MaxImportDescriptors = 256, MaxNameBytes = 128;
    private const long MaxFileBytes = 2L * 1024 * 1024 * 1024;
    private static ExecutableRuntimeReview Unknown(ExecutableRuntimeReviewStatus status) => new(status);

    public static async Task<ExecutableRuntimeReview> ReadSelectedAsync(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return Unknown(ExecutableRuntimeReviewStatus.Unavailable);
        try
        {
            // Reuse Opti's existing local ordinary-file guard, deny write/delete sharing on Windows,
            // reject redirected/remote/alternate-stream syntax and observable stamp drift. Not race-proof identity.
            return await StuttometerReportFile.ReadLocalAsync(path, [".exe"],
                (reader, ct) => Task.FromResult(Inspect(reader, ct)), token,
                () => Unknown(ExecutableRuntimeReviewStatus.SourceChanged)).ConfigureAwait(false)
                ?? Unknown(ExecutableRuntimeReviewStatus.Unavailable);
        }
        catch (System.Security.SecurityException) { return Unknown(ExecutableRuntimeReviewStatus.Unavailable); }
    }

    private readonly record struct Section(uint Rva, ulong MappedSize, uint Raw, uint RawSize);

    public static ExecutableRuntimeReview Inspect(Stream file, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        try { return InspectCore(file, token); }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or OverflowException)
        {
            return Unknown(ExecutableRuntimeReviewStatus.Malformed);
        }
    }

    private static ExecutableRuntimeReview InspectCore(Stream file, CancellationToken token)
    {
        if (!file.CanRead || !file.CanSeek || file.Length is < 64 or > MaxFileBytes)
            return Unknown(ExecutableRuntimeReviewStatus.Malformed);
        long length = file.Length;
        Span<byte> dos = stackalloc byte[64];
        if (!ReadAt(file, length, 0, dos, token) || U16(dos,0) != 0x5a4d)
            return Unknown(ExecutableRuntimeReviewStatus.Malformed);
        uint pe = U32(dos,60);
        Span<byte> coff = stackalloc byte[24];
        if (pe is < 64 or > MaxHeaderOffset || !ReadAt(file,length,pe,coff,token) || U32(coff,0) != 0x00004550)
            return Unknown(ExecutableRuntimeReviewStatus.Malformed);
        ushort rawMachine = U16(coff,4), nSections = U16(coff,6), optionalSize = U16(coff,20), characteristics = U16(coff,22);
        if (rawMachine is not (0x14c or 0x8664)) return Unknown(ExecutableRuntimeReviewStatus.Unsupported);
        if ((characteristics & 2) == 0 || (characteristics & 0x2000) != 0 || nSections is 0 or > MaxSections ||
            optionalSize is < 96 or > MaxOptionalHeader) return Unknown(ExecutableRuntimeReviewStatus.Malformed);
        var machine = rawMachine == 0x14c ? ExecutableMachine.X86 : ExecutableMachine.X64;
        int dirOffset = machine == ExecutableMachine.X86 ? 96 : 112;
        Span<byte> optional = stackalloc byte[MaxOptionalHeader];
        optional = optional[..optionalSize];
        if (!ReadAt(file,length,(long)pe+24,optional,token) || optionalSize < dirOffset ||
            U16(optional,0) != (machine == ExecutableMachine.X86 ? 0x10b : 0x20b))
            return Unknown(ExecutableRuntimeReviewStatus.Malformed);
        uint directoryCount = U32(optional,dirOffset-4), headerSize = U32(optional,60);
        long sectionTable = (long)pe+24+optionalSize;
        if (directoryCount > 16 || dirOffset+directoryCount*8 > optionalSize ||
            headerSize < sectionTable+nSections*40L || headerSize > length)
            return Unknown(ExecutableRuntimeReviewStatus.Malformed);
        // A managed AnyCPU image's COFF machine is not necessarily the actual runtime bitness.
        if (directoryCount >= 15 && (U32(optional,dirOffset+14*8) != 0 || U32(optional,dirOffset+14*8+4) != 0))
            return Unknown(ExecutableRuntimeReviewStatus.Unsupported);
        var sections = new Section[nSections];
        Span<byte> section = stackalloc byte[40];
        for (int i=0; i<nSections; i++)
        {
            if (!ReadAt(file,length,sectionTable+i*40L,section,token)) return Unknown(ExecutableRuntimeReviewStatus.Malformed);
            uint virtualSize=U32(section,8), rva=U32(section,12), rawSize=U32(section,16), raw=U32(section,20);
            ulong mapped=Math.Max(virtualSize,rawSize);
            if (mapped != 0 && ((ulong)rva+mapped > (ulong)uint.MaxValue+1 || rva < headerSize) ||
                rawSize != 0 && (raw < headerSize || (ulong)raw+rawSize > (ulong)length))
                return Unknown(ExecutableRuntimeReviewStatus.Malformed);
            for (int j=0; j<i; j++)
            {
                var previous=sections[j];
                if (Overlap(rva,mapped,previous.Rva,previous.MappedSize) || Overlap(raw,rawSize,previous.Raw,previous.RawSize))
                    return Unknown(ExecutableRuntimeReviewStatus.Malformed);
            }
            sections[i]=new(rva,mapped,raw,rawSize);
        }
        if (directoryCount < 2) return new(ExecutableRuntimeReviewStatus.Complete,machine,false);
        uint importRva=U32(optional,dirOffset+8), importSize=U32(optional,dirOffset+12);
        if (importRva == 0 && importSize == 0) return new(ExecutableRuntimeReviewStatus.Complete,machine,false);
        if (importRva == 0 || importSize is < 20 or > MaxDirectoryBytes ||
            !TryMap(sections,importRva,importSize,out long importOffset,out _)) return Unknown(ExecutableRuntimeReviewStatus.Malformed);
        Span<byte> descriptor=stackalloc byte[20];
        Span<byte> name=stackalloc byte[MaxNameBytes];
        bool found=false;
        for (int i=0; i<=MaxImportDescriptors; i++)
        {
            if (i*20L+20 > importSize || !ReadAt(file,length,importOffset+i*20L,descriptor,token))
                return Unknown(ExecutableRuntimeReviewStatus.Malformed);
            if (descriptor.IndexOfAnyExcept((byte)0) < 0)
                return new(ExecutableRuntimeReviewStatus.Complete,machine,found);
            if (i == MaxImportDescriptors) return Unknown(ExecutableRuntimeReviewStatus.Malformed);
            uint firstThunk=U32(descriptor,16), originalThunk=U32(descriptor,0), nameRva=U32(descriptor,12);
            uint thunkSize=machine==ExecutableMachine.X86?4u:8u;
            if (firstThunk==0 || !TryMap(sections,firstThunk,thunkSize,out _,out _) ||
                originalThunk!=0 && !TryMap(sections,originalThunk,thunkSize,out _,out _) ||
                nameRva==0 || !TryMap(sections,nameRva,1,out long nameOffset,out uint available))
                return Unknown(ExecutableRuntimeReviewStatus.Malformed);
            int nameLimit=(int)Math.Min(available,MaxNameBytes);
            if (!ReadAt(file,length,nameOffset,name[..nameLimit],token)) return Unknown(ExecutableRuntimeReviewStatus.Malformed);
            int end=name[..nameLimit].IndexOf((byte)0);
            if (end<=0) return Unknown(ExecutableRuntimeReviewStatus.Malformed);
            for (int n=0;n<end;n++) if (name[n] is < 0x20 or > 0x7e) return Unknown(ExecutableRuntimeReviewStatus.Malformed);
            // Compare fixed ASCII allowlist; arbitrary original names are never materialized as strings.
            found |= IsVisualCppV14(name[..end]);
        }
        return Unknown(ExecutableRuntimeReviewStatus.Malformed);
    }

    private static bool IsVisualCppV14(ReadOnlySpan<byte> name) =>
        AsciiEqual(name,"vcruntime140.dll"u8) || AsciiEqual(name,"vcruntime140_1.dll"u8) ||
        AsciiEqual(name,"msvcp140.dll"u8) || AsciiEqual(name,"msvcp140_1.dll"u8) ||
        AsciiEqual(name,"msvcp140_2.dll"u8) || AsciiEqual(name,"msvcp140_atomic_wait.dll"u8) ||
        AsciiEqual(name,"msvcp140_codecvt_ids.dll"u8) || AsciiEqual(name,"concrt140.dll"u8) || AsciiEqual(name,"vcomp140.dll"u8);

    private static bool AsciiEqual(ReadOnlySpan<byte> a,ReadOnlySpan<byte> lower)
    {
        if(a.Length!=lower.Length)return false;
        for(int i=0;i<a.Length;i++)
        {
            byte value=a[i]; if(value is >= (byte)'A' and <= (byte)'Z') value+=32;
            if(value!=lower[i])return false;
        }
        return true;
    }

    private static bool Overlap(uint a,ulong sizeA,uint b,ulong sizeB) =>
        sizeA!=0 && sizeB!=0 && (ulong)a+sizeA>b && (ulong)b+sizeB>a;

    private static bool TryMap(Section[] sections,uint rva,uint count,out long offset,out uint available)
    {
        foreach(var s in sections)
        {
            if(rva<s.Rva || (ulong)rva-s.Rva>=s.RawSize)continue;
            uint rel=rva-s.Rva; available=s.RawSize-rel;
            if(count<=available){offset=(long)s.Raw+rel;return true;}
        }
        offset=0;available=0;return false;
    }

    private static bool ReadAt(Stream stream,long fileLength,long offset,Span<byte> output,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(offset<0 || offset>fileLength-output.Length)return false;
        stream.Position=offset;
        int read=0;
        while(read<output.Length)
        {
            token.ThrowIfCancellationRequested();
            int n=stream.Read(output[read..]);if(n<=0)return false;read+=n;
        }
        return true;
    }
    private static ushort U16(ReadOnlySpan<byte> b,int offset)=>BinaryPrimitives.ReadUInt16LittleEndian(b[offset..]);
    private static uint U32(ReadOnlySpan<byte> b,int offset)=>BinaryPrimitives.ReadUInt32LittleEndian(b[offset..]);
}
