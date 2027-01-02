using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Opti.SoftwareDownloadQualification;

// Own inert synthetic files only. Native branch requires explicit external fixture
// authorization and a separately qualified Windows x64 NTFS venue. Not product code.
internal static class NativeCustodyWitness
{
    const uint ReadData=0x1,WriteData=0x2,AddDirectory=0x4,Traverse=0x20,ReadAttributes=0x80,
        Delete=0x10000,Synchronize=0x100000;
    const uint GenericRead=0x80000000,GenericWrite=0x40000000;
    const uint ShareRead=1,ShareWrite=2,ShareDelete=4;
    const uint FileOpen=1,FileCreate=2,DirectoryFile=1,NonDirectoryFile=0x40,
        SynchronousNonAlert=0x20,OpenReparsePoint=0x00200000,Created=2,Opened=1;
    const uint ObjCaseInsensitive=0x40,ObjDontReparse=0x1000;
    const uint AttributeDirectory=0x10,AttributeReparse=0x400;
    const int FileStandardInfo=1,FileRenameInfo=3,FileDispositionInfo=4,
        FileAttributeTagInfo=9,FileIdInfo=18;
    const int NameNotFound=unchecked((int)0xC0000034),ShareViolation=unchecked((int)0xC0000043);
    const int ErrorFileExists=80,ErrorAlreadyExists=183;
    const int StreamHeader=20;
    static readonly byte[] Zone=Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=3\r\n");
    static readonly byte[] ZoneName=Encoding.Unicode.GetBytes(":Zone.Identifier:$DATA");
    static readonly byte[] CollisionBytes=[1,4,9,16];
    static int _nativeCalls;

    readonly record struct Identity(byte[] Bytes)
    {
        public bool Same(Identity other)=>Bytes is {Length:24}&&other.Bytes is {Length:24}&&Bytes.AsSpan().SequenceEqual(other.Bytes);
        public bool SameVolume(Identity other)=>Bytes is {Length:24}&&other.Bytes is {Length:24}&&Bytes.AsSpan(0,8).SequenceEqual(other.Bytes.AsSpan(0,8));
    }
    sealed class Owned(SafeFileHandle h,Identity id,bool directory)
    {
        internal readonly SafeFileHandle Handle=h;
        internal readonly Identity Id=id;
        internal readonly bool Directory=directory;
        internal bool Retain;
    }
    sealed class WitnessException(string stage):Exception {internal string Stage{get;}=stage;}
    static void Check(bool yes,string stage){if(!yes)throw new WitnessException(stage);}
    static void Count()=>Interlocked.Increment(ref _nativeCalls);

    internal static async Task<int> Run(CancellationToken cancellation=default)
    {
        if(!OperatingSystem.IsWindows()||RuntimeInformation.OSArchitecture!=Architecture.X64||RuntimeInformation.ProcessArchitecture!=Architecture.X64||IntPtr.Size!=8||
           Environment.GetEnvironmentVariable("OPTI_OWNED_FILE_NATIVE_WITNESS")!="1")
        {
            Console.WriteLine("OWNED_FILE_NATIVE=UNAVAILABLE;reason=ExplicitWindowsFixtureScopeRequired;nativeCalls=0");return 2;
        }
        // Never accepts a user path. Use actual local system temp only, no root
        // directory creation and no writes to anything except a FILE_CREATED child.
        try{PortableContracts();}catch{Console.WriteLine("OWNED_FILE_NATIVE=UNAVAILABLE;reason=AbiContractFailed;nativeCalls=0;production=Unavailable");return 2;}
        SafeFileHandle? root=null;
        Owned? strictDir=null,dir=null,source=null,collision=null,cancelled=null;
        string? strictDirName=null,dirname=null; Identity rootId=default;
        string stage="RootUnavailable";
        bool passed=false,renamed=false,cleanup=true,qualifiedRoot=false;
        try
        {
            string temp=Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            Check(Path.IsPathFullyQualified(temp)&&temp.Length is >3 and <240&&
                temp[1]==':'&&char.IsAsciiLetter(temp[0])&&temp[2]=='\\'&&
                !temp.StartsWith("\\\\",StringComparison.Ordinal)&&!temp.Contains('/',StringComparison.Ordinal),
                "RootUnavailable");
            // Do not assume filesystem from drive. Absolute root is OPEN only;
            // subsequent calls are single-component relative names with held root.
            root=OpenChecked(null,"\\??\\"+temp,ReadData|AddDirectory|Traverse|ReadAttributes|Synchronize,
                ShareRead|ShareWrite,FileOpen,OpenReparsePoint|SynchronousNonAlert,Opened,"RootUnavailable");
            rootId=ReadIdentity(root,directory:true,expectedBytes:null,"RootIdentity");
            Check(IsLocalFixedNtfs(root,temp),"RootNotLocalFixedNtfs");
            qualifiedRoot=true;
            // Prove strict directory sharing in a separate, never-renamed empty
            // owned directory. MS-FSA FileRenameInformation can internally open
            // the destination directory for FILE_ADD_FILE, so a write-denying
            // handle on that directory can prevent even a no-replace attempt.
            strictDirName="opti-owned-"+Guid.NewGuid().ToString("N");
            strictDir=CreateOwned(root,rootId,strictDirName,true,"StrictDirectoryCreate");
            Check(Stable(strictDir,null)&&IsLocalFixedNtfs(strictDir.Handle,temp)&&rootId.Same(TryReadRoot(root)),"StrictDirectoryIdentity");
            Check(RejectedOpen(root,strictDirName,GenericWrite|Synchronize,ShareRead|ShareWrite|ShareDelete,ShareViolation),"DirectoryWriteShareDenial");
            Check(RejectedOpen(root,strictDirName,Delete|Synchronize,ShareRead|ShareWrite|ShareDelete,ShareViolation),"DirectoryDeleteShareDenial");
            Check(Stable(strictDir,null)&&rootId.Same(TryReadRoot(root)),"StrictDirectoryIdentity");
            cleanup=DisposeOwned(strictDir,root,strictDirName);
            strictDir=null;
            Check(cleanup,"StrictDirectoryCleanup");
            // The separate rename-only directory intentionally permits write
            // sharing, but still denies delete sharing and remains held. Do
            // not claim its writes/reparse metadata are serialized.
            dirname="opti-owned-"+Guid.NewGuid().ToString("N");
            dir=CreateOwned(root,rootId,dirname,true,"DirectoryCreate",renameDirectory:true);
            Check(Stable(dir,null)&&IsLocalFixedNtfs(dir.Handle,temp)&&ReadIdentity(root,true,null,"RootIdentity").Same(rootId),"DirectoryIdentity");
            source=CreateOwned(dir.Handle,dir.Id,"fixture-source.bin",false,"FileCreate");
            collision=CreateOwned(dir.Handle,dir.Id,"fixture-collision.bin",false,"CollisionCreate");
            WriteInert(collision,CollisionBytes,"CollisionData");
            cancelled=CreateOwned(dir.Handle,dir.Id,"fixture-cancel.bin",false,"CancelCreate");
            using(var borrowed=new SafeFileHandle(cancelled.Handle.DangerousGetHandle(),ownsHandle:false))
            using(var heldStream=new FileStream(borrowed,FileAccess.ReadWrite,4096,isAsync:false))
            {
                var result=await PortableTests.CancelAfterPrefixAsync(heldStream);
                Check(result.Outcome==TransferOutcome.Cancelled&&result.VerifiedBytes==0,"CancelTransfer");
                heldStream.Flush(flushToDisk:true);
            }
            Check(Stable(cancelled,3)&&ReadDataExact(cancelled.Handle,PortableTests.Data[..3]),"CancelPartialReadback");
            // Cancellation never renames or marks the partial. Delete only the
            // exact retained object and prove original relative name absent.
            cleanup=DisposeOwned(cancelled,dir.Handle,"fixture-cancel.bin");
            cancelled=null;
            Check(cleanup,"CancelCleanup");
            Check(Stable(source,0)&&Stable(dir,null),"PreTransferIdentity");
            using(var borrowed=new SafeFileHandle(source.Handle.DangerousGetHandle(),ownsHandle:false))
            using(var heldStream=new FileStream(borrowed,FileAccess.ReadWrite,4096,isAsync:false))
            using(var fake=PortableTests.SuccessFake())
            {
                var transfer=await BoundedVendorTransport.CopySyntheticAsync(PortableTests.Asset,heldStream,fake,cancellation);
                Check(transfer.Outcome==TransferOutcome.VerifiedBytes&&transfer.VerifiedBytes==PortableTests.Data.Length&&fake.Calls==2,"Transfer");
                heldStream.Flush(flushToDisk:true);
            }
            Check(Stable(source,PortableTests.Data.Length)&&ReadDataExact(source.Handle,PortableTests.Data),"DataReadback");
            // These are OPEN-only adversarial attempts, never overwrite/truncate.
            Check(RejectedOpen(dir,"fixture-source.bin",GenericWrite|Synchronize,ShareRead|ShareWrite|ShareDelete,ShareViolation),"WriteShareDenial");
            Check(RejectedOpen(dir,"fixture-source.bin",Delete|Synchronize,ShareRead|ShareWrite|ShareDelete,ShareViolation),"DeleteShareDenial");
            Check(RejectedOpen(root,dirname,Delete|Synchronize,ShareRead|ShareWrite|ShareDelete,ShareViolation),"RenameDirectoryDeleteShareDenial");
            Check(Stable(dir,null)&&Stable(source,PortableTests.Data.Length),"PreMarkerIdentity");
            Check(WriteZone(source.Handle),"ZoneWrite");
            Check(Stable(source,PortableTests.Data.Length)&&ReadDataExact(source.Handle,PortableTests.Data)&&VerifyBackup(source.Handle,PortableTests.Data),"ZoneReadback");
            // No-overwrite collision must fail, preserve exact two original objects.
            Check(Stable(dir,null)&&rootId.Same(TryReadRoot(root))&&Stable(source,PortableTests.Data.Length)&&Stable(collision,CollisionBytes.Length),"PreCollisionIdentity");
            var collisionRename=Rename(source.Handle,dir.Handle,"fixture-collision.bin");
            if(collisionRename.Success)
            {
                // An unexpected rename could have removed/replaced a name.
                // Never attempt cleanup based on the old namespace assumptions.
                source.Retain=true;collision.Retain=true;dir.Retain=true;
                throw new WitnessException("CollisionUnexpectedSuccess");
            }
            Check(collisionRename.Error is ErrorFileExists or ErrorAlreadyExists,CollisionRenameReason(collisionRename.Error));
            Check(Stable(dir,null)&&rootId.Same(TryReadRoot(root))&&Stable(source,PortableTests.Data.Length)&&Stable(collision,CollisionBytes.Length)&&
                IndependentRead(dir,"fixture-source.bin",source,PortableTests.Data,zone:true)&&
                IndependentRead(dir,"fixture-collision.bin",collision,CollisionBytes,zone:false),"CollisionReadback");
            Check(Stable(dir,null)&&rootId.Same(TryReadRoot(root))&&Stable(source,PortableTests.Data.Length),"PreRenameIdentity");
            stage="Rename";
            cancellation.ThrowIfCancellationRequested(); // last boundary; after commit report readback, not cancellation
            var finalRename=Rename(source.Handle,dir.Handle,"fixture-final.bin");
            Check(finalRename.Success,FinalRenameReason(finalRename.Error));
            renamed=true;
            stage="PostRenameIndeterminate";
            // During final readback original handle still denies new writers/deletion.
            // If readback cannot establish the exact published object, do not claim
            // success or attempt a path-based cleanup/rollback.
            Check(Stable(dir,null)&&rootId.Same(TryReadRoot(root))&&Stable(source,PortableTests.Data.Length)&&
                IndependentRead(dir,"fixture-final.bin",source,PortableTests.Data,zone:true)&&
                RejectedOpen(dir,"fixture-source.bin",GenericRead|Synchronize,ShareRead|ShareWrite|ShareDelete,NameNotFound)&&
                rootId.Same(TryReadRoot(root)),stage);
            // No actual reparse-tag mutation/serialization test is qualified here.
            // Shared-handle denial and no-reparse attribute brackets are a helpful
            // but insufficient witness; production remains unavailable.
            passed=true;stage="ReparseMutationNotQualified";
        }
        catch(WitnessException e)
        {
            stage=e.Stage;
            if(renamed&&source is not null)source.Retain=true;
            if(stage=="CreationIdentityUncertain") {cleanup=false;if(dir is not null)dir.Retain=true;if(strictDir is not null)strictDir.Retain=true;}
        }
        catch(OperationCanceledException) when(!renamed){stage="CancelledBeforeRename";}
        catch(Exception){if(renamed&&source is not null)source.Retain=true;}
        finally
        {
            // Source/collision are disposed only using exact retained handles. A
            // subsequent OPEN-only absence witness never deletes any replacement.
            if(dir is not null&&(!Stable(dir,null)||root is null||!rootId.Same(TryReadRoot(root))))
            {
                dir.Retain=true;
                if(source is not null)source.Retain=true;
                if(collision is not null)collision.Retain=true;
                if(cancelled is not null)cancelled.Retain=true;
            }
            cleanup=DisposeOwned(source,dir?.Handle,renamed?"fixture-final.bin":"fixture-source.bin")&&cleanup;
            cleanup=DisposeOwned(collision,dir?.Handle,"fixture-collision.bin")&&cleanup;
            cleanup=DisposeOwned(cancelled,dir?.Handle,"fixture-cancel.bin")&&cleanup;
            if(dir is not null&&(!cleanup||root is null||!rootId.Same(TryReadRoot(root))))dir.Retain=true;
            cleanup=DisposeOwned(dir,root,dirname)&&cleanup;
            if(strictDir is not null&&(root is null||!rootId.Same(TryReadRoot(root))))strictDir.Retain=true;
            cleanup=DisposeOwned(strictDir,root,strictDirName)&&cleanup;
            root?.Dispose();
        }
        if(!cleanup){Console.WriteLine($"OWNED_FILE_NATIVE=INDETERMINATE;reason=CleanupIncomplete;nativeCalls={_nativeCalls};production=Unavailable");return 1;}
        if(!passed){Console.WriteLine($"OWNED_FILE_NATIVE={(qualifiedRoot?"FAIL":"UNAVAILABLE")};reason={stage};nativeCalls={_nativeCalls};production=Unavailable");return qualifiedRoot?1:2;}
        Console.WriteLine($"OWNED_FILE_NATIVE=PARTIAL;reason={stage};inertTransfer=PASS;cancelPartialCleanup=PASS;heldIdentity=PASS;shareDenial=PASS;strictDirectoryShareDenial=PASS;renameDirectoryWriteSharing=Allowed;renameDirectoryDeleteShareDenial=PASS;marker=PASS;noReplace=PASS;independentReadback=PASS;cleanup=PASS;nativeCalls={_nativeCalls};production=Unavailable");
        return 2; // deliberately not FULL qualification, even when every implemented step passes
    }

    static Owned CreateOwned(SafeFileHandle root,Identity rootId,string name,bool directory,string stage,bool renameDirectory=false)
    {
        Check(ValidLeaf(name),"InvalidOwnedName");
        Check(ReadIdentity(root,true,null,stage).Same(rootId),stage);
        uint access=directory?ReadData|WriteData|AddDirectory|Traverse|ReadAttributes|Delete|Synchronize:
            GenericRead|GenericWrite|Delete|Synchronize;
        uint options=(directory?DirectoryFile:NonDirectoryFile)|SynchronousNonAlert|OpenReparsePoint;
        var(status,handle,information)=Open(root,name,access,OwnedShare(directory,renameDirectory),FileCreate,options);
        if(status!=0){handle?.Dispose();throw new WitnessException(stage);}
        if(handle is null||handle.IsInvalid||information!=Created)
        {handle?.Dispose();throw new WitnessException("CreationIdentityUncertain");}
        try
        {
            var id=ReadIdentity(handle,directory,directory?null:0,stage);
            Check(id.SameVolume(rootId)&&ReadIdentity(root,true,null,stage).Same(rootId),stage);
            return new(handle,id,directory);
        }
        catch
        {
            // We cannot prove that the returned handle is the expected created
            // directory/file identity. Close only; never path-delete on failure.
            handle.Dispose();
            throw new WitnessException("CreationIdentityUncertain");
        }
    }

    static uint OwnedShare(bool directory,bool renameDirectory)
    {
        Check(!renameDirectory||directory,"InvalidRenameDirectorySharing");
        return renameDirectory?ShareRead|ShareWrite:ShareRead;
    }
    static string CollisionRenameReason(int error)=>error switch
    {
        5=>"CollisionRenameAccessDenied",32=>"CollisionRenameSharingViolation",87=>"CollisionRenameInvalidParameter",_=>"CollisionRenameOtherError"
    };
    static string FinalRenameReason(int error)=>error switch
    {
        5=>"FinalRenameAccessDenied",32=>"FinalRenameSharingViolation",87=>"FinalRenameInvalidParameter",
        ErrorFileExists or ErrorAlreadyExists=>"FinalRenameDestinationExists",_=>"FinalRenameOtherError"
    };

    static bool ValidLeaf(string s)=>s is "fixture-source.bin" or "fixture-collision.bin" or "fixture-final.bin" or "fixture-cancel.bin"||
        s.Length==43&&s.StartsWith("opti-owned-",StringComparison.Ordinal)&&
        s.AsSpan(11).ToArray().All(Uri.IsHexDigit);

    static SafeFileHandle OpenChecked(SafeFileHandle? root,string name,uint access,uint sharing,uint disposition,
        uint options,uint expectedInfo,string stage)
    {
        var (status,h,information)=Open(root,name,access,sharing,disposition,options);
        if(status!=0||h is null||h.IsInvalid||information!=expectedInfo){h?.Dispose();throw new WitnessException(stage);}
        return h;
    }
    static (int Status,SafeFileHandle? Handle,ulong Information) Open(SafeFileHandle? root,string name,uint access,uint sharing,uint disposition,uint options)
    {
        Check(root is null?disposition==FileOpen:ValidLeaf(name),"InvalidOwnedName");
        int bytes=Encoding.Unicode.GetByteCount(name);
        Check(bytes is >0 and <65532,"InvalidOwnedName");
        IntPtr chars=IntPtr.Zero,ustr=IntPtr.Zero;
        bool rootAddRef=false;
        try
        {
            chars=Marshal.StringToHGlobalUni(name);
            var us=new UnicodeString{Length=(ushort)bytes,MaximumLength=(ushort)(bytes+2),Buffer=chars};
            ustr=Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());Marshal.StructureToPtr(us,ustr,false);
            root?.DangerousAddRef(ref rootAddRef);
            var oa=new ObjectAttributes{Length=(uint)Marshal.SizeOf<ObjectAttributes>(),RootDirectory=root?.DangerousGetHandle()??IntPtr.Zero,
                ObjectName=ustr,Attributes=ObjCaseInsensitive|ObjDontReparse};
            Count();
            int status=NtCreateFile(out var file,access,ref oa,out var ios,IntPtr.Zero,disposition==FileCreate?0x80u:0u,sharing,disposition,options,IntPtr.Zero,0);
            return(status,file,ios.Information.ToUInt64());
        }
        finally
        {
            if(rootAddRef)root!.DangerousRelease();
            if(ustr!=IntPtr.Zero)Marshal.FreeHGlobal(ustr);
            if(chars!=IntPtr.Zero)Marshal.FreeHGlobal(chars);
        }
    }

    static bool RejectedOpen(Owned dir,string name,uint access,uint share,int expected)=>
        Stable(dir,null)&&RejectedOpen(dir.Handle,name,access,share,expected)&&Stable(dir,null);
    static bool RejectedOpen(SafeFileHandle dir,string name,uint access,uint share,int expected)
    {
        var(status,h,_)=Open(dir,name,access,share,FileOpen,OpenReparsePoint|SynchronousNonAlert);
        h?.Dispose();return status==expected;
    }
    static Identity ReadIdentity(SafeFileHandle h,bool directory,long? expectedBytes,string stage)
    {
        var attr=new byte[8];var standard=new byte[24];var id=new byte[24];
        Count();Check(GetFileInformationByHandleEx(h,FileAttributeTagInfo,attr,(uint)attr.Length),stage);
        uint flags=BinaryPrimitives.ReadUInt32LittleEndian(attr),tag=BinaryPrimitives.ReadUInt32LittleEndian(attr.AsSpan(4));
        Count();Check(GetFileInformationByHandleEx(h,FileStandardInfo,standard,(uint)standard.Length),stage);
        long eof=BinaryPrimitives.ReadInt64LittleEndian(standard.AsSpan(8));uint links=BinaryPrimitives.ReadUInt32LittleEndian(standard.AsSpan(16));
        Check((flags&AttributeReparse)==0&&tag==0&&((flags&AttributeDirectory)!=0)==directory&&
            standard[20]==0&&(standard[21]!=0)==directory&&
            (directory||links==1)&&(!expectedBytes.HasValue||eof==expectedBytes.Value),stage);
        Count();Check(GetFileInformationByHandleEx(h,FileIdInfo,id,(uint)id.Length)&&id.AsSpan(8,16).ToArray().Any(b=>b!=0),stage);
        return new(id);
    }
    static bool Stable(Owned owned,long? bytes)
    {
        try{return !owned.Handle.IsClosed&&!owned.Handle.IsInvalid&&
            ReadIdentity(owned.Handle,owned.Directory,bytes,"IdentityDrift").Same(owned.Id);}catch{return false;}
    }
    static bool IsLocalFixedNtfs(SafeFileHandle h,string temp)
    {
        // Both actual drive and held-volume evidence: no mapped drive, named
        // streams required, and documented FileFsDeviceInformation must succeed.
        Count();if(GetDriveTypeW(temp[..3])!=3)return false; // DRIVE_FIXED
        // GUID-path availability is another held-handle locality prerequisite.
        // Never print or use the returned path for writes or cleanup.
        var finalPath=new StringBuilder(512);
        Count();uint pathLength=GetFinalPathNameByHandleW(h,finalPath,(uint)finalPath.Capacity,1); // VOLUME_NAME_GUID
        if(pathLength==0||pathLength>=finalPath.Capacity||!VolumeGuidPath(finalPath.ToString()))return false;
        var fs=new StringBuilder(32);
        Count();if(!GetVolumeInformationByHandleW(h,null,0,out _,out _,out var flags,fs,(uint)fs.Capacity)||
            fs.ToString()!="NTFS"||(flags&0x00040000)==0)return false; // FILE_NAMED_STREAMS
        var device=new byte[8];
        Count();int status=NtQueryVolumeInformationFile(h,out var ios,device,(uint)device.Length,4);
        return status==0&&ios.Information.ToUInt64()==8&&LocalDiskDevice(device);
    }
    static bool VolumeGuidPath(string value)
    {
        const string prefix=@"\\?\Volume{";
        if(!value.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)||value.Length<=prefix.Length+37||
            value[prefix.Length+36]!='}'||value[prefix.Length+37]!='\\')return false;
        return Guid.TryParseExact(value.Substring(prefix.Length,36),"D",out var guid)&&guid!=Guid.Empty;
    }
    static bool LocalDiskDevice(ReadOnlySpan<byte> b)=>b.Length==8&&
        BinaryPrimitives.ReadUInt32LittleEndian(b) is 7 or 8&& // FILE_DEVICE_DISK / DISK_FILE_SYSTEM
        (BinaryPrimitives.ReadUInt32LittleEndian(b[4..])&0x10)==0; // FILE_REMOTE_DEVICE

    static void WriteInert(Owned file,byte[] content,string stage)
    {
        Check(Stable(file,0),stage);
        using var borrowed=new SafeFileHandle(file.Handle.DangerousGetHandle(),false);
        using var s=new FileStream(borrowed,FileAccess.ReadWrite,4096,false);
        s.Write(content);s.Flush(flushToDisk:true);
        Check(Stable(file,content.Length)&&ReadDataExact(file.Handle,content),stage);
    }
    static bool ReadDataExact(SafeFileHandle handle,byte[] expected)
    {
        using var borrowed=new SafeFileHandle(handle.DangerousGetHandle(),false);
        using var s=new FileStream(borrowed,FileAccess.Read,4096,false);
        s.Position=0;var data=new byte[expected.Length];int pos=0;
        while(pos<data.Length){int n=s.Read(data,pos,data.Length-pos);if(n==0)return false;pos+=n;}
        return s.ReadByte()==-1&&CryptographicOperations.FixedTimeEquals(SHA256.HashData(data),SHA256.HashData(expected));
    }
    static bool IndependentRead(Owned dir,string name,Owned original,byte[] data,bool zone)
    {
        if(!Stable(dir,null)||!Stable(original,data.Length))return false;
        using var read=OpenChecked(dir.Handle,name,GenericRead|Synchronize,ShareRead|ShareWrite|ShareDelete,FileOpen,
            NonDirectoryFile|OpenReparsePoint|SynchronousNonAlert,Opened,"IndependentOpen");
        return ReadIdentity(read,false,data.Length,"IndependentIdentity").Same(original.Id)&&ReadDataExact(read,data)&&
            (!zone||VerifyBackup(read,data))&&ReadIdentity(read,false,data.Length,"IndependentIdentity").Same(original.Id)&&
            Stable(dir,null)&&Stable(original,data.Length);
    }

    static (bool Success,int Error) Rename(SafeFileHandle file,SafeFileHandle dir,string leaf)
    {
        bool held=false;
        try
        {
            dir.DangerousAddRef(ref held);
            var buffer=RenameBuffer(dir.DangerousGetHandle().ToInt64(),leaf);
            Count();bool success=SetFileInformationByHandle(file,FileRenameInfo,buffer,(uint)buffer.Length);
            return(success,success?0:Marshal.GetLastWin32Error());
        }
        finally{if(held)dir.DangerousRelease();}
    }
    static Identity TryReadRoot(SafeFileHandle h)
    {
        try{return ReadIdentity(h,true,null,"RootIdentity");}catch{return default;}
    }
    static bool DisposeOwned(Owned? owned,SafeFileHandle? parent,string? knownLeaf)
    {
        if(owned is null)return true;
        bool marked=false;
        try
        {
            if(owned.Retain||!Stable(owned,null))return false;
            Count();marked=SetFileInformationByHandle(owned.Handle,FileDispositionInfo,[1],1);
        }
        catch{return false;}
        finally{owned.Handle.Dispose();}
        if(!marked||parent is null||knownLeaf is null)return false;
        // Exact OPEN-only witness of name absence, no path or replacement cleanup.
        try{return RejectedOpen(parent,knownLeaf,GenericRead|Synchronize,ShareRead|ShareWrite|ShareDelete,NameNotFound);}
        catch{return false;}
    }

    static bool WriteZone(SafeFileHandle h)
    {
        var bytes=ZoneEnvelope();IntPtr context=IntPtr.Zero;bool ok=false,abort=false;
        try
        {
            int offset=0;
            while(offset<bytes.Length)
            {
                var remaining=bytes.AsSpan(offset).ToArray();
                Count();
                if(!BackupWrite(h,remaining,(uint)remaining.Length,out uint n,false,false,ref context)||n==0||n>remaining.Length)
                    return false;
                offset+=(int)n;
            }
            ok=true;
        }
        finally
        {
            if(context!=IntPtr.Zero){Count();abort=BackupWrite(h,[],0,out _,true,false,ref context);}
            else abort=true;
        }
        Count();return ok&&abort&&FlushFileBuffers(h);
    }
    static bool VerifyBackup(SafeFileHandle h,byte[] expected)
    {
        IntPtr context=IntPtr.Zero;bool ok=false,abort=false;
        try
        {
            using var whole=new MemoryStream();var buffer=new byte[512];
            while(whole.Length<=4096)
            {
                Count();
                if(!BackupRead(h,buffer,(uint)buffer.Length,out uint n,false,false,ref context)||n>buffer.Length)return false;
                if(n==0){ok=ExactBackupRead(whole.ToArray(),expected);break;}
                if(whole.Length+n>4096)return false;
                whole.Write(buffer,0,(int)n);
            }
        }
        finally
        {
            if(context!=IntPtr.Zero){Count();abort=BackupRead(h,[],0,out _,true,false,ref context);}
            else abort=true;
        }
        return ok&&abort;
    }

    static byte[] Header(uint kind,byte[] name,byte[] data)
    {
        var b=new byte[StreamHeader+name.Length+data.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(b,kind);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(8),checked((ulong)data.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16),checked((uint)name.Length));
        name.CopyTo(b,StreamHeader);data.CopyTo(b,StreamHeader+name.Length);return b;
    }
    static byte[] ZoneEnvelope()=>Header(4,ZoneName,Zone);
    static bool ExactBackupRead(ReadOnlySpan<byte> b,byte[] expected)
    {
        if(b.Length>4096)return false;
        bool dataSeen=false,zoneSeen=false;
        while(!b.IsEmpty)
        {
            if(b.Length<StreamHeader)return false;
            uint kind=BinaryPrimitives.ReadUInt32LittleEndian(b),attr=BinaryPrimitives.ReadUInt32LittleEndian(b[4..]);
            ulong dataLen=BinaryPrimitives.ReadUInt64LittleEndian(b[8..]);uint nameLen=BinaryPrimitives.ReadUInt32LittleEndian(b[16..]);
            if(attr!=0||nameLen>128||(nameLen&1)!=0||dataLen>4096||(ulong)(b.Length-StreamHeader)<dataLen+nameLen)return false;
            var name=b.Slice(StreamHeader,(int)nameLen);var content=b.Slice(StreamHeader+(int)nameLen,(int)dataLen);
            if(kind==1&&!dataSeen&&name.IsEmpty&&content.SequenceEqual(expected))dataSeen=true;
            else if(kind==4&&!zoneSeen&&name.SequenceEqual(ZoneName)&&content.SequenceEqual(Zone))zoneSeen=true;
            else return false;
            b=b[(StreamHeader+(int)nameLen+(int)dataLen)..];
        }
        return dataSeen&&zoneSeen;
    }
    static byte[] RenameBuffer(long heldRoot,string leaf)
    {
        Check(leaf is "fixture-final.bin" or "fixture-collision.bin","InvalidRename");
        var name=Encoding.Unicode.GetBytes(leaf);var buffer=new byte[Math.Max(24,20+name.Length)];
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(8),heldRoot);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(16),(uint)name.Length);
        name.CopyTo(buffer,20);return buffer;
    }

    internal static void PortableContracts()
    {
        Check(IntPtr.Size==8&&Marshal.SizeOf<UnicodeString>()==16&&Marshal.SizeOf<ObjectAttributes>()==48&&
            Marshal.SizeOf<IoStatusBlock>()==16,"Abi");
        Check(Marshal.OffsetOf<UnicodeString>(nameof(UnicodeString.Buffer)).ToInt32()==8&&
            Marshal.OffsetOf<ObjectAttributes>(nameof(ObjectAttributes.RootDirectory)).ToInt32()==8,"Abi");
        Check(VolumeGuidPath(@"\\?\Volume{00000000-0000-0000-0000-000000000001}\fixture")&&
            !VolumeGuidPath(@"\\?\UNC\server\share"),"VolumeGuidPath");
        var local=new byte[8];local[0]=7;Check(LocalDiskDevice(local),"LocalDevice");
        local[4]=0x10;Check(!LocalDiskDevice(local),"RemoteDevice");
        Check(ValidLeaf("opti-owned-"+new string('a',32))&&!ValidLeaf("../fixture-source.bin")&&
            !ValidLeaf("fixture-final.bin:Zone.Identifier")&&!ValidLeaf("fixture-final.bin\\x"),"Leaf");
        var data=PortableTests.Data;var original=Header(1,[],data);var marker=ZoneEnvelope();
        Check(ExactBackupRead([..original,..marker],data)&&!ExactBackupRead(marker,data)&&
            !ExactBackupRead([..original,..marker,..marker],data)&&!ExactBackupRead([..original,..marker[..^1]],data),"Stream");
        var bad=marker.ToArray();bad[0]=3;Check(!ExactBackupRead([..original,..bad],data),"StreamKind");
        bad=marker.ToArray();bad[^1]^=1;Check(!ExactBackupRead([..original,..bad],data),"StreamData");
        var rename=RenameBuffer(123,"fixture-final.bin");
        Check(rename.Take(8).All(x=>x==0)&&BinaryPrimitives.ReadInt64LittleEndian(rename.AsSpan(8))==123&&
            BinaryPrimitives.ReadInt32LittleEndian(rename.AsSpan(16))==Encoding.Unicode.GetByteCount("fixture-final.bin")&&
            Encoding.Unicode.GetString(rename,20,Encoding.Unicode.GetByteCount("fixture-final.bin"))=="fixture-final.bin","RenameAbi");
        Check(OwnedShare(true,false)==ShareRead&&OwnedShare(false,false)==ShareRead&&
            OwnedShare(true,true)==(ShareRead|ShareWrite),"SeparatedDirectorySharing");
        bool invalidSharingRejected=false;
        try{_ = OwnedShare(false,true);}catch(WitnessException e){invalidSharingRejected=e.Stage=="InvalidRenameDirectorySharing";}
        Check(invalidSharingRejected,"FileSharingUnchanged");
        Check(CollisionRenameReason(32)=="CollisionRenameSharingViolation"&&CollisionRenameReason(5)=="CollisionRenameAccessDenied"&&
            FinalRenameReason(87)=="FinalRenameInvalidParameter"&&FinalRenameReason(183)=="FinalRenameDestinationExists", "TypedRenameReasons");
        Check(_nativeCalls==0,"NoNativeCalls");
    }

    [StructLayout(LayoutKind.Sequential)] struct UnicodeString{public ushort Length,MaximumLength;public IntPtr Buffer;}
    [StructLayout(LayoutKind.Sequential)] struct ObjectAttributes
    {public uint Length;public IntPtr RootDirectory,ObjectName;public uint Attributes;public IntPtr SecurityDescriptor,SecurityQualityOfService;}
    [StructLayout(LayoutKind.Sequential)] struct IoStatusBlock{public IntPtr Status;public UIntPtr Information;}
    [DllImport("ntdll.dll")] static extern int NtCreateFile(out SafeFileHandle file,uint access,ref ObjectAttributes oa,out IoStatusBlock ios,
        IntPtr allocationSize,uint attrs,uint sharing,uint disposition,uint options,IntPtr ea,uint eaLength);
    [DllImport("ntdll.dll")] static extern int NtQueryVolumeInformationFile(SafeFileHandle file,out IoStatusBlock ios,
        [Out] byte[] info,uint size,int infoClass);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)] static extern uint GetDriveTypeW(string root);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern uint GetFinalPathNameByHandleW(SafeFileHandle h,StringBuilder path,uint size,uint flags);
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool SetFileInformationByHandle(SafeFileHandle file,int infoClass,[In] byte[] info,uint size);
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle file,int infoClass,[Out] byte[] info,uint size);
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool FlushFileBuffers(SafeFileHandle h);
    [DllImport("kernel32.dll",SetLastError=true,CharSet=CharSet.Unicode,ExactSpelling=true)] [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool GetVolumeInformationByHandleW(SafeFileHandle h,StringBuilder? name,uint nameSize,out uint serial,
        out uint maxComponent,out uint flags,StringBuilder fs,uint fsSize);
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool BackupWrite(SafeFileHandle file,[In] byte[] buffer,uint bytes,out uint written,
        [MarshalAs(UnmanagedType.Bool)] bool abort,[MarshalAs(UnmanagedType.Bool)] bool processSecurity,ref IntPtr context);
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool BackupRead(SafeFileHandle file,[Out] byte[] buffer,uint bytes,out uint read,
        [MarshalAs(UnmanagedType.Bool)] bool abort,[MarshalAs(UnmanagedType.Bool)] bool processSecurity,ref IntPtr context);
}
