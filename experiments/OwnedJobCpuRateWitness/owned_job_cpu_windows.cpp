// SOURCE ONLY: no native launch is authorized by this file. A distinct reviewed
// Windows fixture workflow/image/gate is required before enabling the constant.
#ifndef _WIN32_WINNT
#define _WIN32_WINNT 0x0A00
#endif
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <bcrypt.h>
#include <algorithm>
#include <array>
#include <cstdint>
#include <cstddef>
#include <climits>
#include <cwchar>
#include <iostream>
#include <memory>
#include <string>
#include <vector>
#include "owned_job_cpu_witness.hpp"
#pragma comment(lib,"bcrypt.lib")
#pragma comment(lib,"advapi32.lib")
using namespace opti::owned_job_cpu;
namespace {
constexpr bool NativeObservationEnabled=false;
constexpr wchar_t Branch[]=L"dots/opti-2.4.0-owned-job-cpu-witness";
constexpr DWORD Magic=0x4f4a4350; // fixed local fixture protocol
struct Handle {
    HANDLE h{};
    Handle()=default; explicit Handle(HANDLE value):h(value){}
    ~Handle(){if(valid())CloseHandle(h);}
    Handle(const Handle&)=delete;Handle& operator=(const Handle&)=delete;
    bool valid()const{return h&&h!=INVALID_HANDLE_VALUE;}
    void reset(HANDLE value=nullptr){if(valid())CloseHandle(h);h=value;}
};
struct Shared {
    DWORD magic, version;
    volatile LONG state;
    alignas(8) volatile LONG64 progress, digest;
};
struct Attributes {
    std::vector<unsigned char> storage; LPPROC_THREAD_ATTRIBUTE_LIST value{};
    ~Attributes(){if(value)DeleteProcThreadAttributeList(value);}
    bool init(){SIZE_T size=0;InitializeProcThreadAttributeList(nullptr,2,0,&size);if(!size||size>65536)return false;storage.resize(size);auto p=reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(storage.data());if(!InitializeProcThreadAttributeList(p,2,0,&size))return false;value=p;return true;}
};
std::wstring env(const wchar_t* key){wchar_t text[256]{};DWORD n=GetEnvironmentVariableW(key,text,256);return n&&n<256?std::wstring(text,n):L"";}
bool hex(const std::wstring& s,std::size_t n){return s.size()==n&&s.find_first_not_of(L"0123456789abcdef")==std::wstring::npos&&s.find_first_not_of(L'0')!=std::wstring::npos;}
bool gate(){return NativeObservationEnabled&&sizeof(void*)==8&&env(L"OPTI_OWNED_JOB_CPU_RATE_WITNESS")==L"1"&&
    env(L"GITHUB_ACTIONS")==L"true"&&env(L"RUNNER_ENVIRONMENT")==L"github-hosted"&&env(L"RUNNER_OS")==L"Windows"&&
    env(L"RUNNER_ARCH")==L"X64"&&env(L"GITHUB_REPOSITORY")==L"alexkuz2014/Opti"&&env(L"GITHUB_REPOSITORY_ID")==L"1449877776"&&
    env(L"GITHUB_EVENT_NAME")==L"pull_request"&&env(L"GITHUB_RUN_ATTEMPT")==L"1"&&env(L"GITHUB_HEAD_REF")==Branch&&
    hex(env(L"OPTI_OWNED_JOB_CPU_EXPECTED_HEAD"),40)&&hex(env(L"OPTI_OWNED_JOB_CPU_EXPECTED_BASE"),40)&&
    hex(env(L"OPTI_OWNED_JOB_CPU_EXPECTED_TREE"),40)&&hex(env(L"OPTI_OWNED_JOB_CPU_IMAGE_SHA256"),64)&&
    env(L"OPTI_ECOQOS_GUARDIAN_WINDOWS_SMOKE").empty()&&env(L"OPTI_BRAIN_HOSTED_GPU_PREFERENCE_WITNESS").empty();}
std::uint64_t timebits(FILETIME t){return(static_cast<std::uint64_t>(t.dwHighDateTime)<<32)|t.dwLowDateTime;}
bool times(HANDLE process,std::uint64_t& birth,std::uint64_t& cpu){FILETIME c{},e{},k{},u{};if(!GetProcessTimes(process,&c,&e,&k,&u))return false;auto a=timebits(k),b=timebits(u);if(a>UINT64_MAX-b)return false;birth=timebits(c);cpu=a+b;return birth!=0;}
bool alive(HANDLE h){return WaitForSingleObject(h,0)==WAIT_TIMEOUT;}
bool nonInherited(HANDLE h){DWORD flags=0;return h&&h!=INVALID_HANDLE_VALUE&&GetHandleInformation(h,&flags)&&!(flags&HANDLE_FLAG_INHERIT);}
bool exactText(const std::wstring&a,const std::wstring&b){return _wcsicmp(a.c_str(),b.c_str())==0;}
std::wstring stripPrefix(std::wstring p){if(p.rfind(L"\\\\?\\",0)==0)p.erase(0,4);return p;}
bool plainLocalPath(const std::wstring& p){
    if(p.size()<4||p.size()>260||!((p[0]>=L'A'&&p[0]<=L'Z')||(p[0]>=L'a'&&p[0]<=L'z'))||p[1]!=L':'||p[2]!=L'\\')return false;
    auto root=p.substr(0,3);wchar_t fs[16]{};if(GetDriveTypeW(root.c_str())!=DRIVE_FIXED||!GetVolumeInformationW(root.c_str(),nullptr,0,nullptr,nullptr,nullptr,fs,16)||_wcsicmp(fs,L"NTFS")!=0)return false;
    for(std::size_t at=3;;){auto slash=p.find(L'\\',at);auto part=p.substr(at,slash==std::wstring::npos?std::wstring::npos:slash-at);if(part.empty()||part==L"."||part==L"..")return false;
        auto prefix=p.substr(0,slash);DWORD attr=GetFileAttributesW(prefix.c_str());if(attr==INVALID_FILE_ATTRIBUTES||(attr&FILE_ATTRIBUTE_REPARSE_POINT))return false;
        if(slash==std::wstring::npos)return !(attr&FILE_ATTRIBUTE_DIRECTORY);if(!(attr&FILE_ATTRIBUTE_DIRECTORY))return false;at=slash+1;}
}
std::wstring modulePath(){wchar_t text[4096]{};DWORD n=GetModuleFileNameW(nullptr,text,4096);return n&&n<4096?stripPrefix(std::wstring(text,n)):L"";}
std::wstring imagePath(HANDLE h){wchar_t text[4096]{};DWORD n=4096;if(!QueryFullProcessImageNameW(h,0,text,&n)||!n||n>=4096)return {};return stripPrefix(std::wstring(text,n));}
bool sameFile(const BY_HANDLE_FILE_INFORMATION&a,const BY_HANDLE_FILE_INFORMATION&b){return a.dwVolumeSerialNumber==b.dwVolumeSerialNumber&&a.nFileIndexHigh==b.nFileIndexHigh&&a.nFileIndexLow==b.nFileIndexLow&&a.nFileSizeHigh==b.nFileSizeHigh&&a.nFileSizeLow==b.nFileSizeLow&&timebits(a.ftCreationTime)==timebits(b.ftCreationTime)&&timebits(a.ftLastWriteTime)==timebits(b.ftLastWriteTime)&&a.dwFileAttributes==b.dwFileAttributes&&a.nNumberOfLinks==1&&b.nNumberOfLinks==1;}
bool imageHash(HANDLE file,const std::wstring& wanted){
    LARGE_INTEGER size{};if(!GetFileSizeEx(file,&size)||size.QuadPart<=0||size.QuadPart>32*1024*1024)return false;
    std::vector<unsigned char> bytes(static_cast<std::size_t>(size.QuadPart));DWORD read=0;
    if(!ReadFile(file,bytes.data(),static_cast<DWORD>(bytes.size()),&read,nullptr)||read!=bytes.size())return false;
    BCRYPT_ALG_HANDLE alg{};if(BCryptOpenAlgorithmProvider(&alg,BCRYPT_SHA256_ALGORITHM,nullptr,0)<0)return false;
    unsigned char digest[32]{};auto status=BCryptHash(alg,nullptr,0,bytes.data(),static_cast<ULONG>(bytes.size()),digest,32);BCryptCloseAlgorithmProvider(alg,0);if(status<0)return false;
    static constexpr wchar_t digits[]=L"0123456789abcdef";std::wstring actual;actual.reserve(64);for(auto b:digest){actual+=digits[b>>4];actual+=digits[b&15];}return actual==wanted;
}
bool accountSession(HANDLE a,HANDLE b){
    Handle ta,tb;HANDLE x{},y{};if(!OpenProcessToken(a,TOKEN_QUERY,&x))return false;ta.reset(x);if(!OpenProcessToken(b,TOKEN_QUERY,&y))return false;tb.reset(y);
    if(!nonInherited(ta.h)||!nonInherited(tb.h))return false;
    struct TokenRead {std::vector<unsigned char> bytes;PSID sid{};DWORD session{};};
    auto read=[](HANDLE h,TokenRead& out){
        DWORD n=0;if(GetTokenInformation(h,TokenUser,nullptr,0,&n)||GetLastError()!=ERROR_INSUFFICIENT_BUFFER||n<sizeof(TOKEN_USER)||n>65536)return false;
        out.bytes.resize(n);DWORD actual=0;
        if(!GetTokenInformation(h,TokenUser,out.bytes.data(),n,&actual)||actual<sizeof(TOKEN_USER)||actual>n)return false;
        auto user=reinterpret_cast<const TOKEN_USER*>(out.bytes.data());auto ptr=reinterpret_cast<std::uintptr_t>(user->User.Sid);
        auto base=reinterpret_cast<std::uintptr_t>(out.bytes.data());constexpr auto header=offsetof(SID,SubAuthority);
        if(ptr%alignof(SID)!=0||ptr<base||ptr-base>actual||actual-(ptr-base)<header)return false;
        auto sid=reinterpret_cast<const SID*>(ptr);auto count=sid->SubAuthorityCount;
        if(count>SID_MAX_SUB_AUTHORITIES||header+sizeof(DWORD)*count>actual-(ptr-base))return false;
        out.sid=user->User.Sid;if(!IsValidSid(out.sid)||GetLengthSid(out.sid)!=header+sizeof(DWORD)*count)return false;
        actual=0;return GetTokenInformation(h,TokenSessionId,&out.session,sizeof(out.session),&actual)&&actual==sizeof(out.session);
    };
    TokenRead ar,br;return read(ta.h,ar)&&read(tb.h,br)&&ar.session==br.session&&EqualSid(ar.sid,br.sid);
}
bool queryRate(HANDLE job,Rate& rate){JOBOBJECT_CPU_RATE_CONTROL_INFORMATION info{};DWORD len=0;if(!QueryInformationJobObject(job,JobObjectCpuRateControlInformation,&info,sizeof(info),&len)||len!=sizeof(info))return false;rate={info.ControlFlags,info.CpuRate};return true;}
bool writeRate(HANDLE job,Rate rate){JOBOBJECT_CPU_RATE_CONTROL_INFORMATION info{};info.ControlFlags=rate.flags;info.CpuRate=rate.basis_points;return SetInformationJobObject(job,JobObjectCpuRateControlInformation,&info,sizeof(info))!=FALSE;}
bool members(HANDLE job,DWORD expected){JOBOBJECT_BASIC_ACCOUNTING_INFORMATION info{};DWORD len=0;return QueryInformationJobObject(job,JobObjectBasicAccountingInformation,&info,sizeof(info),&len)&&len==sizeof(info)&&info.ActiveProcesses==expected;}
bool membership(HANDLE process,HANDLE job,bool expected){BOOL in=FALSE;return IsProcessInJob(process,job,&in)&&((in!=FALSE)==expected);}
std::uint64_t counter(volatile LONG64* at){auto value=InterlockedCompareExchange64(at,0,0);return value<0?UINT64_MAX:static_cast<std::uint64_t>(value);}
int worker(){
    // Fixed role only. The worker has no policy/job/process handles and accepts
    // only its own inherited anonymous mapping + stop event via explicit std slots.
    if(!gate())return 77;
    HANDLE map=GetStdHandle(STD_INPUT_HANDLE),stop=GetStdHandle(STD_OUTPUT_HANDLE);
    if(!map||map==INVALID_HANDLE_VALUE||!stop||stop==INVALID_HANDLE_VALUE||map==stop)return 2;
    auto* data=static_cast<Shared*>(MapViewOfFile(map,FILE_MAP_READ|FILE_MAP_WRITE,0,0,sizeof(Shared)));if(!data)return 2;
    int rc=2;
    if(data->magic==Magic&&data->version==1&&InterlockedCompareExchange(&data->state,1,0)==0){
        LARGE_INTEGER freq{},start{},now{};
        if(QueryPerformanceFrequency(&freq)&&freq.QuadPart>0&&freq.QuadPart<=1000000000LL&&QueryPerformanceCounter(&start)){
            std::uint64_t state=0x123456789abcdefULL;auto last=start.QuadPart;
            for(;;){DWORD signal=WaitForSingleObject(stop,0);if(signal==WAIT_OBJECT_0){rc=0;break;}if(signal!=WAIT_TIMEOUT)break;
                if(!QueryPerformanceCounter(&now)||now.QuadPart<last||now.QuadPart-start.QuadPart>25*freq.QuadPart)break;last=now.QuadPart;
                for(int i=0;i<8192;++i){state^=state<<13;state^=state>>7;state^=state<<17;}
                InterlockedExchange64(&data->digest,static_cast<LONG64>(state&0x7fffffffffffffffULL));InterlockedIncrement64(&data->progress);
            }
        }
        InterlockedExchange(&data->state,rc==0?2:3);
    }
    UnmapViewOfFile(data);return rc;
}

class NativePort final:public Port {
    Handle image_,job_,map_,stop_,process_;
    Shared* data_{}; std::wstring path_; BY_HANDLE_FILE_INFORMATION image_id_{};
    Stamp stamp_{};std::int64_t frequency_{},last_tick_{};int writes_{};bool retired_{};
    bool readTick(std::int64_t& tick){LARGE_INTEGER f{},t{};if(!QueryPerformanceFrequency(&f)||f.QuadPart!=frequency_||!QueryPerformanceCounter(&t)||t.QuadPart<last_tick_)return false;last_tick_=tick=t.QuadPart;return true;}
    bool ticks100ns(std::int64_t start,std::int64_t end,std::uint64_t& result){if(start<0||end<start||end-start>30*frequency_)return false;result=static_cast<std::uint64_t>(end-start)*10000000ULL/static_cast<std::uint64_t>(frequency_);return true;}
    bool sameImage(){
        BY_HANDLE_FILE_INFORMATION held{},fresh{};
        if(!plainLocalPath(path_)||!GetFileInformationByHandle(image_.h,&held)||!sameFile(held,image_id_)||!exactText(imagePath(process_.h),path_))return false;
        Handle reopened(CreateFileW(path_.c_str(),GENERIC_READ,FILE_SHARE_READ,nullptr,OPEN_EXISTING,FILE_FLAG_OPEN_REPARSE_POINT,nullptr));
        return reopened.valid()&&nonInherited(reopened.h)&&GetFileInformationByHandle(reopened.h,&fresh)&&sameFile(fresh,image_id_);
    }
    bool owns(){
        std::uint64_t birth{},cpu{},parent_birth{},parent_cpu{};
        if(retired_||!nonInherited(process_.h)||!nonInherited(job_.h)||!alive(process_.h)||GetProcessId(process_.h)!=stamp_.worker||!times(process_.h,birth,cpu)||birth!=stamp_.worker_birth||
           !times(GetCurrentProcess(),parent_birth,parent_cpu)||parent_birth!=stamp_.protected_birth||GetCurrentProcessId()!=stamp_.protected_role||
           !sameImage()||!accountSession(process_.h,GetCurrentProcess())||!members(job_.h,1)||!membership(process_.h,job_.h,true)||!membership(GetCurrentProcess(),job_.h,false))return false;
        // Recheck the same held lifetime after the independent custody observations.
        return nonInherited(process_.h)&&nonInherited(job_.h)&&alive(process_.h)&&times(process_.h,birth,cpu)&&birth==stamp_.worker_birth;
    }
    NativePort()=default;
public:
    ~NativePort()override{if(data_)UnmapViewOfFile(data_);}
    static std::unique_ptr<NativePort> Create(){
        if(!gate())return {};SYSTEM_INFO si{};GetNativeSystemInfo(&si);
        if(GetActiveProcessorGroupCount()!=1||si.dwNumberOfProcessors<1||si.dwNumberOfProcessors>8)return {};
        auto p=std::unique_ptr<NativePort>(new NativePort);LARGE_INTEGER freq{},tick{};
        if(!QueryPerformanceFrequency(&freq)||freq.QuadPart<=0||freq.QuadPart>1000000000LL||!QueryPerformanceCounter(&tick)||tick.QuadPart<0)return {};
        p->frequency_=freq.QuadPart;p->last_tick_=tick.QuadPart;
        p->path_=modulePath();if(!plainLocalPath(p->path_))return {};
        p->image_.reset(CreateFileW(p->path_.c_str(),GENERIC_READ,FILE_SHARE_READ,nullptr,OPEN_EXISTING,FILE_FLAG_OPEN_REPARSE_POINT,nullptr));
        wchar_t final_path[4096]{};if(!p->image_.valid())return {};DWORD n=GetFinalPathNameByHandleW(p->image_.h,final_path,4096,FILE_NAME_NORMALIZED|VOLUME_NAME_DOS);
        if(!n||n>=4096||!exactText(stripPrefix(std::wstring(final_path,n)),p->path_)||!GetFileInformationByHandle(p->image_.h,&p->image_id_)||
            (p->image_id_.dwFileAttributes&(FILE_ATTRIBUTE_REPARSE_POINT|FILE_ATTRIBUTE_DIRECTORY))||p->image_id_.nNumberOfLinks!=1||!imageHash(p->image_.h,env(L"OPTI_OWNED_JOB_CPU_IMAGE_SHA256")))return {};
        p->job_.reset(CreateJobObjectW(nullptr,nullptr));DWORD handle_flags=0;
        if(!p->job_.valid()||!GetHandleInformation(p->job_.h,&handle_flags)||(handle_flags&HANDLE_FLAG_INHERIT)||!members(p->job_.h,0))return {};
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{};limits.BasicLimitInformation.LimitFlags=JOB_OBJECT_LIMIT_ACTIVE_PROCESS|JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;limits.BasicLimitInformation.ActiveProcessLimit=1;
        if(!SetInformationJobObject(p->job_.h,JobObjectExtendedLimitInformation,&limits,sizeof(limits)))return {};
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION verified_limits{};DWORD verified_size=0;
        if(!QueryInformationJobObject(p->job_.h,JobObjectExtendedLimitInformation,&verified_limits,sizeof(verified_limits),&verified_size)||verified_size!=sizeof(verified_limits)||
           verified_limits.BasicLimitInformation.LimitFlags!=limits.BasicLimitInformation.LimitFlags||verified_limits.BasicLimitInformation.ActiveProcessLimit!=1)return {};
        // Infrastructure original 100% cap, only on the newly created empty job.
        Rate observed{};if(!writeRate(p->job_.h,original)||!queryRate(p->job_.h,observed)||observed!=original||!membership(GetCurrentProcess(),p->job_.h,false))return {};
        p->map_.reset(CreateFileMappingW(INVALID_HANDLE_VALUE,nullptr,PAGE_READWRITE,0,sizeof(Shared),nullptr));p->stop_.reset(CreateEventW(nullptr,TRUE,FALSE,nullptr));
        if(!p->map_.valid()||!p->stop_.valid())return {};
        p->data_=static_cast<Shared*>(MapViewOfFile(p->map_.h,FILE_MAP_READ|FILE_MAP_WRITE,0,0,sizeof(Shared)));if(!p->data_)return {};
        p->data_->magic=Magic;p->data_->version=1;p->data_->state=0;p->data_->progress=0;p->data_->digest=0;
        Handle child_map,child_stop;HANDLE dup{};auto self=GetCurrentProcess();
        if(!DuplicateHandle(self,p->map_.h,self,&dup,SECTION_MAP_READ|SECTION_MAP_WRITE,TRUE,0))return {};child_map.reset(dup);
        if(!DuplicateHandle(self,p->stop_.h,self,&dup,SYNCHRONIZE,TRUE,0))return {};child_stop.reset(dup);
        Attributes attrs;if(!attrs.init())return {};
        HANDLE inherited[]={child_map.h,child_stop.h};HANDLE jobs[]={p->job_.h};
        if(!UpdateProcThreadAttribute(attrs.value,0,PROC_THREAD_ATTRIBUTE_HANDLE_LIST,inherited,sizeof(inherited),nullptr,nullptr)||
           !UpdateProcThreadAttribute(attrs.value,0,PROC_THREAD_ATTRIBUTE_JOB_LIST,jobs,sizeof(jobs),nullptr,nullptr))return {};
        STARTUPINFOEXW startup{};startup.StartupInfo.cb=sizeof(startup);startup.StartupInfo.dwFlags=STARTF_USESTDHANDLES;startup.StartupInfo.hStdInput=child_map.h;startup.StartupInfo.hStdOutput=child_stop.h;startup.StartupInfo.hStdError=child_stop.h;startup.lpAttributeList=attrs.value;
        auto command=L"\""+p->path_+L"\" --owned-worker";PROCESS_INFORMATION pi{};
        // The only created process is the exact held own image, child role, atomically
        // in our fixed anonymous job. Never open/reassign an existing PID.
        if(!CreateProcessW(p->path_.c_str(),command.data(),nullptr,nullptr,TRUE,EXTENDED_STARTUPINFO_PRESENT|CREATE_SUSPENDED|CREATE_NO_WINDOW,nullptr,nullptr,&startup.StartupInfo,&pi))return {};
        p->process_.reset(pi.hProcess);Handle thread(pi.hThread);child_map.reset();child_stop.reset();
        std::uint64_t birth{},cpu{},parent_birth{},parent_cpu{};
        if(!times(p->process_.h,birth,cpu)||!times(self,parent_birth,parent_cpu))return {};
        p->stamp_={reinterpret_cast<std::uintptr_t>(p->job_.h),pi.dwProcessId,birth,GetCurrentProcessId(),parent_birth};
        if(!p->owns()||!queryRate(p->job_.h,observed)||observed!=original||ResumeThread(thread.h)!=1)return {};
        for(int i=0;i<200;++i){if(InterlockedCompareExchange(&p->data_->state,0,0)==1)return p;if(!alive(p->process_.h))return {};Sleep(10);}
        return {};
    }
    std::optional<Snapshot> Read()override{
        Rate observed{};if(!owns()||!queryRate(job_.h,observed)||!owns())return {};
        return Snapshot{stamp_,observed,true,true,true,true,true,true,1};
    }
    bool ChangeRate(Rate exact)override{
        Rate expected=writes_==0?original:capped;
        if((writes_==0&&exact!=capped)||(writes_==1&&exact!=original)||writes_>1)return false;
        auto before=Read();if(!before||before->rate!=expected)return false;
        ++writes_;return writeRate(job_.h,exact); // no CAS; outer independent readback is mandatory
    }
    MeasurementRead Measure()override{
        Rate expected=writes_==1?capped:original;auto initial=Read();if(!initial||initial->rate!=expected)return {{},true};
        std::int64_t begin_bracket{},start{},end{},end_bracket{};std::uint64_t birth{},cpu0{},cpu1{},bracket{};
        if(!readTick(begin_bracket)||!times(process_.h,birth,cpu0)||birth!=stamp_.worker_birth)return {{},true};
        auto units0=counter(&data_->progress);if(units0==UINT64_MAX)return {{},false};
        if(!readTick(start)||start>INT64_MAX-2*frequency_)return {{},true};
        if(!ticks100ns(begin_bracket,start,bracket)||bracket>200000)return {{},false};
        std::array<std::uint64_t,40> late{};DWORD misses=0;
        for(int i=1;i<=40;++i){std::int64_t due=start+frequency_*i/20,now{};if(!readTick(now))return {{},true};
            for(int wait=0;now<due&&wait<4;++wait){auto remain=due-now;auto milli=static_cast<DWORD>((remain*1000+frequency_-1)/frequency_);Sleep(std::max<DWORD>(1,milli));if(!readTick(now))return {{},true};}
            if(now<due||!ticks100ns(due,now,late[static_cast<std::size_t>(i-1)]))return {{},false};if(late[static_cast<std::size_t>(i-1)]>=500000)++misses;
        }
        if(!readTick(end)||!times(process_.h,birth,cpu1)||birth!=stamp_.worker_birth)return {{},true};
        auto units1=counter(&data_->progress);if(!readTick(end_bracket))return {{},true};
        auto final=Read();if(!final||final->rate!=expected)return {{},true};
        std::uint64_t elapsed{};if(units1==UINT64_MAX||!ticks100ns(start,end,elapsed)||!ticks100ns(end,end_bracket,bracket)||bracket>200000)return {{},false};
        std::sort(late.begin(),late.end());return {Window{elapsed,cpu0,cpu1,units0,units1,late[37],late.back(),40,misses},false};
    }
    bool Retire()override{
        if(retired_)return false;retired_=true;DWORD code=0;
        // Graceful own stop only. On any failure destruction closes its own anonymous
        // kill-on-close job; that is not reported as successful restoration/cleanup.
        return SetEvent(stop_.h)&&WaitForSingleObject(process_.h,5000)==WAIT_OBJECT_0&&GetExitCodeProcess(process_.h,&code)&&code==0&&
            InterlockedCompareExchange(&data_->state,0,0)==2&&members(job_.h,0);
    }
};
void report(const Receipt& r){
    std::cout<<"OWNED_JOB_CPU_NATIVE_V1 outcome="<<static_cast<int>(r.outcome)<<" apply="<<r.apply_attempts<<" restore="<<r.restore_attempts<<" reads="<<r.read_attempts<<" applied="<<r.applied_readback<<" original="<<r.original_readback<<" retirementAttempts="<<r.retirement_attempts<<" gracefulOwnedExit="<<r.cleanup;
    auto print=[](const char* label,const std::optional<Measurement>& m){if(m)std::cout<<" "<<label<<"="<<m->elapsed<<","<<m->cpu<<","<<m->units<<","<<m->heartbeat_p95<<","<<m->heartbeat_max<<","<<m->heartbeat_samples<<","<<m->deadline_misses;};
    print("before",r.before);print("during",r.during);print("after",r.after);std::cout<<" production=0 fps=0 foreignQuality=0 cas=0 membershipReversible=0 durability=0\n";
}
}
int wmain(int argc,wchar_t**argv){
    if(!gate())return 77;
    if(argc==2&&std::wstring(argv[1])==L"--owned-worker")return worker();
    if(argc!=1)return 2;
    try{auto port=NativePort::Create();if(!port){std::cout<<"OWNED_JOB_CPU_NATIVE_V1 unavailable=1\n";return 2;}Witness w;auto result=w.RunOnce(*port);report(result);return result.outcome==Outcome::RestoredMeasuredRelief?0:2;}
    catch(...){std::cout<<"OWNED_JOB_CPU_NATIVE_V1 failed=1\n";return 2;}
}
