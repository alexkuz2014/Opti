// Independent private Opti adapter; upstream is included/linked at exact pin only.
#if !defined(_WIN64) || !defined(OPTI_PRIVATE_PM_FIXTURE_ONLY)
#error This adapter may only be built in the separate private x64 Windows fixture.
#endif
#define NOMINMAX
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <evntcons.h>
#include <tdh.h>
#include <array>
#include <vector>
#include <memory>
#include <algorithm>
#include <cstddef>
#include <climits>
#include <cstring>
#include <limits>
#include <new>
#include "opti_pm_fixture.h"
#include "PresentData/PresentMonTraceConsumer.hpp"
#include "PresentData/ETW/Microsoft_Windows_DXGI.h"
#include "IntelPresentMon/CommonUtilities/log/GlobalPolicy.h"

static_assert(sizeof(void*) == 8 && sizeof(wchar_t) == 2);
static_assert(sizeof(OpmConfig) == 80 && sizeof(OpmTerminal) == 128 && sizeof(OpmSummary) == 48);
namespace {
// No product or actual source admission in this experimental build. This gate
// is not exposed as a build property, CLI option, environment variable or export.
constexpr bool kOwnedLiveReceiptQualified = false;
constexpr uint32_t kMaxPairs = 4096;
constexpr ULONG kMaxMeta = 128 * 1024;
constexpr size_t kMetaHead = offsetof(TRACE_EVENT_INFO, EventPropertyInfoArray);
constexpr GUID kDxgi{0xca11c036,0x0102,0x4a2d,{0xa6,0xad,0xf0,0x3c,0xfe,0xd5,0xd3,0xc9}};
// Exact pinned candidate. Actual installed TDH Start AND Stop must match;
// successful Start-only proof cannot satisfy this fixture.
constexpr EVENT_DESCRIPTOR kStart{42,0,0x10,0,1,9,0x8000000000000002ull};
constexpr EVENT_DESCRIPTOR kStop {43,0,0x10,0,2,9,0x8000000000000002ull};
static_assert(Microsoft_Windows_DXGI::Present_Start::Id == 42 && Microsoft_Windows_DXGI::Present_Stop::Id == 43);
static_assert(Microsoft_Windows_DXGI::Present_Start::Version == 0 && Microsoft_Windows_DXGI::Present_Stop::Version == 0);
static_assert(Microsoft_Windows_DXGI::Present_Start::Opcode == 1 && Microsoft_Windows_DXGI::Present_Stop::Opcode == 2);

enum Field : unsigned { Swap, Flags, Sync, Result, FieldCount };
constexpr const wchar_t* names[] = {L"pIDXGISwapChain", L"Flags", L"SyncInterval", L"Result"};
struct Meta {
    std::vector<uint8_t> bytes;
    std::array<unsigned,FieldCount> offset{};
    std::array<USHORT,FieldCount> type{}, out_type{}, length{};
    unsigned mask{}, total{};
};
struct OwnedHandle {
    HANDLE h{};
    ~OwnedHandle(){ if(h) CloseHandle(h); }
    OwnedHandle()=default;
    OwnedHandle(const OwnedHandle&)=delete;
    OwnedHandle& operator=(const OwnedHandle&)=delete;
};
bool same_guid(const GUID& a,const GUID& b) noexcept { return !!IsEqualGUID(a,b); }
bool same_descriptor(const EVENT_DESCRIPTOR& a,const EVENT_DESCRIPTOR& b) noexcept {
    return a.Id==b.Id && a.Version==b.Version && a.Channel==b.Channel && a.Level==b.Level &&
        a.Opcode==b.Opcode && a.Task==b.Task && a.Keyword==b.Keyword;
}
uint64_t time64(FILETIME t) noexcept { return (uint64_t(t.dwHighDateTime)<<32)|t.dwLowDateTime; }
bool target_alive(HANDLE h,const OpmConfig& c) noexcept {
    if(!h || GetProcessId(h)!=c.target_pid || WaitForSingleObject(h,0)!=WAIT_TIMEOUT) return false;
    FILETIME creation{},exit{},kernel{},user{};
    return GetProcessTimes(h,&creation,&exit,&kernel,&user) && time64(creation)==c.target_creation_filetime &&
        WaitForSingleObject(h,0)==WAIT_TIMEOUT;
}
bool valid_config(const OpmConfig& c) noexcept {
    return c.size==sizeof(c) && c.abi==OPM_ABI_VERSION &&
        (c.source_kind==OPM_SYNTHETIC_NO_ETW || c.source_kind==OPM_OWNED_WARP_RECEIPT) &&
        c.target_pid!=0 && c.target_pid!=GetCurrentProcessId() && c.target_creation_filetime!=0 &&
        c.borrowed_target_handle!=0 && c.borrowed_target_handle!=UINT64_MAX &&
        (c.owner_token_hi || c.owner_token_lo) && c.qpc_frequency>0 && c.qpc_frequency<=10000000000ull &&
        c.qpc_first>0 && c.qpc_first<c.qpc_measure_start && c.qpc_measure_start<c.qpc_last &&
        c.qpc_last<=uint64_t(INT64_MAX) && c.qpc_last-c.qpc_first<=120*c.qpc_frequency;
}
bool match_name(const uint8_t* bytes,size_t size,size_t minimum,ULONG at,const wchar_t* expected) noexcept {
    if(at<minimum || at>=size || at%sizeof(wchar_t)!=0) return false;
    for(size_t i=0;i<32;++i){
        if(i*sizeof(wchar_t)>size-at || size-at-i*sizeof(wchar_t)<sizeof(wchar_t))return false;
        wchar_t ch{};std::memcpy(&ch,bytes+at+i*sizeof(wchar_t),sizeof(ch));
        if(ch!=expected[i])return false;
        if(ch==0)return true;
    }
    return false;
}
bool numeric_output(USHORT out) noexcept {
    return out==TDH_OUTTYPE_NULL || out==TDH_OUTTYPE_HEXINT32 || out==TDH_OUTTYPE_HEXINT64 ||
        out==TDH_OUTTYPE_INT || out==TDH_OUTTYPE_UNSIGNEDINT || out==TDH_OUTTYPE_LONG || out==TDH_OUTTYPE_UNSIGNEDLONG;
}
bool valid_field(Field f,const EVENT_PROPERTY_INFO& p) noexcept {
    if(p.Flags!=0 || p.count!=1 || p.nonStructType.MapNameOffset!=0) return false;
    const auto type=p.nonStructType.InType, out=p.nonStructType.OutType;
    if(!numeric_output(out) && !(f==Result && out==TDH_OUTTYPE_HRESULT))return false;
    if(f==Swap){
        if(type==TDH_INTYPE_POINTER)return p.length==0 || p.length==8;
        return (type==TDH_INTYPE_UINT64 || type==TDH_INTYPE_HEXINT64) && p.length==8;
    }
    // PresentData's GetPropertyInfo uses declared length for ordinary scalars.
    // Reject even a plausible width-zero scalar template rather than silently
    // constructing incorrect offsets or trusting upstream assert-only checks.
    if(p.length!=4)return false;
    if(f==Flags)return type==TDH_INTYPE_UINT32 || type==TDH_INTYPE_HEXINT32;
    if(f==Sync)return type==TDH_INTYPE_INT32 || type==TDH_INTYPE_UINT32;
    return type==TDH_INTYPE_INT32 || type==TDH_INTYPE_UINT32 || type==TDH_INTYPE_HEXINT32;
}
uint32_t parse_metadata(const TRACE_EVENT_INFO* info,size_t size,bool start,Meta& out) {
    const unsigned count=start?3u:1u;
    const size_t minimum=kMetaHead+count*sizeof(EVENT_PROPERTY_INFO);
    if(!info || size<minimum || size>kMaxMeta || info->DecodingSource!=DecodingSourceXMLFile ||
       info->Flags!=TEMPLATE_EVENT_DATA || info->PropertyCount!=count || info->TopLevelPropertyCount!=count ||
       !same_guid(info->ProviderGuid,kDxgi) || !same_descriptor(info->EventDescriptor,start?kStart:kStop))return OPM_SCHEMA_REJECTED;
    Meta m{};const auto raw=reinterpret_cast<const uint8_t*>(info);
    for(unsigned i=0;i<count;++i){
        const auto& p=info->EventPropertyInfoArray[i];
        unsigned field=FieldCount;
        for(unsigned j=0;j<FieldCount;++j)if(match_name(raw,size,minimum,p.NameOffset,names[j])){field=j;break;}
        if(field==FieldCount || (m.mask&(1u<<field))!=0 || (start?field==Result:field!=Result) ||
           !valid_field(static_cast<Field>(field),p))return OPM_SCHEMA_REJECTED;
        m.offset[field]=m.total; m.total+=field==Swap?8:4; m.mask|=1u<<field;
        m.type[field]=p.nonStructType.InType;m.out_type[field]=p.nonStructType.OutType;m.length[field]=p.length;
    }
    if(m.mask!=(start?7u:8u)||m.total!=(start?16u:4u))return OPM_SCHEMA_REJECTED;
    // Preserve only verified installed/record metadata as parser-local cache.
    m.bytes.assign(raw,raw+size);out=std::move(m);return OPM_OK;
}
template<class Query> uint32_t query_metadata(Query&& query,bool start,Meta& out) {
    ULONG count=0;if(query(nullptr,&count)!=ERROR_INSUFFICIENT_BUFFER || count<kMetaHead || count>kMaxMeta)return OPM_SCHEMA_UNAVAILABLE;
    std::vector<uint64_t> store((count+7)/8,0);ULONG actual=count;
    auto* p=reinterpret_cast<PTRACE_EVENT_INFO>(store.data());
    if(query(p,&actual)!=ERROR_SUCCESS)return OPM_SCHEMA_UNAVAILABLE;
    if(actual>count)return OPM_SCHEMA_REJECTED;
    return parse_metadata(p,actual,start,out);
}
bool same_layout(const Meta& a,const Meta& b) noexcept {
    return a.mask==b.mask && a.total==b.total && a.offset==b.offset && a.type==b.type && a.out_type==b.out_type && a.length==b.length;
}
uint32_t installed_meta(bool start,Meta& out){
    GUID guid=kDxgi;EVENT_DESCRIPTOR desc=start?kStart:kStop;
    return query_metadata([&](PTRACE_EVENT_INFO info,PULONG count){return TdhGetManifestEventInformation(&guid,&desc,info,count);},start,out);
}
bool checked_scalar(EVENT_RECORD& r,const Meta& m,Field field,uint64_t& value) noexcept {
    const ULONG width=field==Swap?8:4;if((m.mask&(1u<<field))==0 || m.offset[field]+width>r.UserDataLength)return false;
    PROPERTY_DATA_DESCRIPTOR desc{};desc.PropertyName=reinterpret_cast<ULONG_PTR>(names[field]);desc.ArrayIndex=ULONG_MAX;
    ULONG actual=0;
    if(TdhGetPropertySize(&r,0,nullptr,1,&desc,&actual)!=ERROR_SUCCESS || actual!=width)return false;
    std::array<BYTE,8> tdh{};
    if(TdhGetProperty(&r,0,nullptr,1,&desc,width,tdh.data())!=ERROR_SUCCESS)return false;
    const auto* raw=static_cast<const BYTE*>(r.UserData)+m.offset[field];
    if(std::memcmp(raw,tdh.data(),width)!=0)return false;
    value=0;std::memcpy(&value,tdh.data(),width);return true;
}
struct Pair {uint64_t start{},stop{},swap{};uint32_t thread{},flags{},sync{};bool measured{},matched{},startup_omitted{};};
bool same_terminal(const OpmConfig& c,const OpmTerminal& t) noexcept {
    return t.size==sizeof(t)&&t.abi==OPM_ABI_VERSION&&t.source_kind==c.source_kind&&t.target_pid==c.target_pid&&
        t.owner_token_hi==c.owner_token_hi&&t.owner_token_lo==c.owner_token_lo&&t.target_creation_filetime==c.target_creation_filetime&&
        t.qpc_frequency==c.qpc_frequency&&t.qpc_first==c.qpc_first&&t.qpc_measure_start==c.qpc_measure_start&&t.qpc_last==c.qpc_last&&t.reserved==0;
}
bool terminal_complete(const OpmTerminal& t) noexcept {
    if(t.source_kind==OPM_SYNTHETIC_NO_ETW){
        // Tests cannot claim nonexistent native loss/stop/query receipt as zero.
        return t.receipt_flags==OPM_RECEIPT_SYNTHETIC_FINISHED&&t.query_status==OPM_UNKNOWN_U32&&t.stop_status==OPM_UNKNOWN_U32&&
            t.close_status==OPM_UNKNOWN_U32&&t.consumer_status==OPM_UNKNOWN_U32&&t.provider_events_lost==OPM_UNKNOWN_U32&&
            t.log_buffers_lost==OPM_UNKNOWN_U32&&t.realtime_buffers_lost==OPM_UNKNOWN_U32&&t.callback_drops==OPM_UNKNOWN_U32&&
            t.normalization_drops==OPM_UNKNOWN_U32;
    }
    // Future exact independent controller contract. It cannot certify its own
    // authenticity, and Begin cannot admit this source in this build.
    return kOwnedLiveReceiptQualified && t.source_kind==OPM_OWNED_WARP_RECEIPT && t.receipt_flags==OPM_RECEIPT_REQUIRED_OWNED&&
        t.query_status==ERROR_SUCCESS&&t.stop_status==ERROR_SUCCESS&&
        (t.close_status==ERROR_SUCCESS||t.close_status==ERROR_CTX_CLOSE_PENDING)&&t.consumer_status==ERROR_SUCCESS&&
        t.provider_events_lost==0&&t.log_buffers_lost==0&&t.realtime_buffers_lost==0&&t.callback_drops==0&&t.normalization_drops==0;
}
} // namespace

struct OpmFixture {
    OpmConfig config{}; OwnedHandle target; Meta start_meta,stop_meta;
    std::unique_ptr<PMTraceConsumer> parser; std::vector<Pair> pairs;
    Pair pending{}; uint64_t last_qpc{},swap{};uint32_t thread{},starts{},stops{},fault{OPM_OK},caller_thread{};
    bool active{},finished{};
    uint32_t fail(uint32_t status) noexcept { if(fault==OPM_OK)fault=status;return fault; }
    uint32_t collect() {
        std::vector<std::shared_ptr<PresentEvent>> completed;parser->DequeuePresentEvents(completed);
        if(parser->GetNumOverflowedPresents()!=0 || completed.size()>kMaxPairs)return fail(OPM_PARSER_MISMATCH);
        for(const auto& p:completed){
            if(!p||p->ProcessId!=config.target_pid||p->ThreadId!=thread||p->SwapChainAddress!=swap||p->Runtime!=Runtime::DXGI||p->PresentFailed)
                return fail(OPM_PARSER_MISMATCH);
            auto it=std::lower_bound(pairs.begin(),pairs.end(),p->PresentStartTime,[](const Pair& a,uint64_t q){return a.start<q;});
            if(it==pairs.end()||it->start!=p->PresentStartTime||it->matched||it->startup_omitted)return fail(OPM_PARSER_MISMATCH);
            // Upstream intentionally discards startup before first stable present.
            // Permit ONLY that first warmup omission, never dropped measured calls.
            if(p->IsLost){if(it!=pairs.begin()||it->measured)return fail(OPM_PARSER_MISMATCH);it->startup_omitted=true;continue;}
            if(!p->IsCompleted||p->TimeInPresent!=it->stop-it->start||p->PresentFlags!=it->flags||p->SyncInterval!=static_cast<int32_t>(it->sync)||
                p->FinalState!=PresentResult::Presented||!p->Displayed.empty())return fail(OPM_PARSER_MISMATCH);
            // FinalState::Presented with display tracking off is only submission completion.
            it->matched=true;
        }
        return OPM_OK;
    }
};

extern "C" uint32_t opti_pm_fixture_begin(const OpmConfig* c,OpmFixture** out) {
    if(!out)return OPM_INVALID;*out=nullptr;
    if(!c||!valid_config(*c))return OPM_INVALID;
    if(c->source_kind==OPM_OWNED_WARP_RECEIPT&&!kOwnedLiveReceiptQualified)return OPM_GATE_CLOSED;
    try{
        auto x=std::make_unique<OpmFixture>();x->config=*c;x->caller_thread=GetCurrentThreadId();
        LARGE_INTEGER freq{};if(!QueryPerformanceFrequency(&freq)||freq.QuadPart!=static_cast<int64_t>(c->qpc_frequency))return OPM_UNAVAILABLE;
        // Never OpenProcess by PID or elevate; acquire a minimal duplicate of the
        // caller's already-held exact fixture child process, not a pseudo/self handle.
        if(!DuplicateHandle(GetCurrentProcess(),reinterpret_cast<HANDLE>(static_cast<uintptr_t>(c->borrowed_target_handle)),GetCurrentProcess(),
           &x->target.h,PROCESS_QUERY_LIMITED_INFORMATION|SYNCHRONIZE,FALSE,0)||!target_alive(x->target.h,*c))return OPM_TARGET_REJECTED;
        uint32_t r=installed_meta(true,x->start_meta);if(r!=OPM_OK)return r;
        r=installed_meta(false,x->stop_meta);if(r!=OPM_OK)return r;
        // Only the isolated fixture library/process: no raw diagnostic logging.
        auto& lp=pmon::util::log::GlobalPolicy::Get();
        lp.SetLogLevel(pmon::util::log::Level::None);lp.SetTraceLevel(pmon::util::log::Level::None);
        lp.SetExceptionTrace(false);lp.SetSehTracing(false);
        x->parser=std::make_unique<PMTraceConsumer>(PMTraceConsumer::PRESENTEVENT_CIRCULAR_BUFFER_SIZE);
        if(!x->parser->hEventsReadyEvent||x->parser->hEventsReadyEvent==INVALID_HANDLE_VALUE)return OPM_UNAVAILABLE;
        auto& p=*x->parser;p.mTrackDisplay=false;p.mTrackGPU=false;p.mTrackGPUVideo=false;p.mTrackInput=false;
        p.mTrackFrameType=false;p.mTrackPMMeasurements=false;p.mTrackAppTiming=false;p.mTrackHybridPresent=false;p.mTrackPcLatency=false;
        p.mTrackProcessState=false;p.mTrackD3D12ShaderCompilation=false;p.mFilteredEvents=true;p.mFilteredProcessIds=true;
        p.mPaceEvents=false;p.mRetimeEvents=false;p.mIsRealtimeSession=true;p.mDeferralTimeLimit=0;
        p.AddTrackedProcessForFiltering(c->target_pid);
        // Exact validated installed manifest cache only. Never accept event-borne
        // metadata or let upstream silently read an unknown schema in release.
        p.mMetadata.metadata_.emplace(EventMetadataKey{kDxgi,kStart},x->start_meta.bytes);
        p.mMetadata.metadata_.emplace(EventMetadataKey{kDxgi,kStop},x->stop_meta.bytes);
        x->pairs.reserve(kMaxPairs);*out=x.release();return OPM_OK;
    }catch(...){return OPM_UNAVAILABLE;}
}

extern "C" uint32_t opti_pm_fixture_ingest(OpmFixture* x,const EVENT_RECORD* source) {
    if(!x||!source||GetCurrentThreadId()!=x->caller_thread||x->finished)return OPM_INVALID;
    if(x->fault!=OPM_OK)return x->fault;
    try{
        if(!target_alive(x->target.h,x->config))return x->fail(OPM_TARGET_REJECTED);
        const auto& h=source->EventHeader;const uint64_t qpc=uint64_t(h.TimeStamp.QuadPart);
        const bool start=same_descriptor(h.EventDescriptor,kStart), stop=same_descriptor(h.EventDescriptor,kStop);
        constexpr USHORT reject=EVENT_HEADER_FLAG_32_BIT_HEADER|EVENT_HEADER_FLAG_STRING_ONLY|EVENT_HEADER_FLAG_TRACE_MESSAGE|EVENT_HEADER_FLAG_CLASSIC_HEADER;
        if(!(start||stop)||!same_guid(h.ProviderId,kDxgi)||h.ProcessId!=x->config.target_pid||h.ThreadId==0||
            h.TimeStamp.QuadPart<=0||qpc<x->config.qpc_first||qpc>x->config.qpc_last||qpc<=x->last_qpc||
            !(h.Flags&EVENT_HEADER_FLAG_64_BIT_HEADER)||(h.Flags&reject)||source->ExtendedDataCount!=0||
            !source->UserData||source->UserDataLength!=(start?16:4))return x->fail(OPM_EVENT_REJECTED);
        if(start&&x->starts>=kMaxPairs)return x->fail(OPM_BOUND);
        // Only copy fixed checked payload from our trusted synchronous owner.
        // No arbitrary record metadata, pointers, path or extra payload survives.
        std::array<BYTE,16> bytes{};std::memcpy(bytes.data(),source->UserData,source->UserDataLength);
        EVENT_RECORD r{};r.EventHeader=h;r.BufferContext=source->BufferContext;r.UserDataLength=source->UserDataLength;r.UserData=bytes.data();
        const auto& installed=start?x->start_meta:x->stop_meta;Meta observed;
        uint32_t s=query_metadata([&](PTRACE_EVENT_INFO i,PULONG n){return TdhGetEventInformation(&r,0,nullptr,i,n);},start,observed);
        if(s!=OPM_OK||!same_layout(installed,observed))return x->fail(OPM_SCHEMA_REJECTED);
        if(start){
            uint64_t swap=0,flags=0,sync=0;
            if(x->active||!checked_scalar(r,installed,Swap,swap)||!checked_scalar(r,installed,Flags,flags)||
               !checked_scalar(r,installed,Sync,sync)||swap==0||flags!=0||sync>4)return x->fail(OPM_EVENT_REJECTED);
            if(x->swap==0){x->swap=swap;x->thread=h.ThreadId;}
            if(swap!=x->swap||h.ThreadId!=x->thread)return x->fail(OPM_EVENT_REJECTED);
            if(x->starts==0&&qpc>=x->config.qpc_measure_start)return x->fail(OPM_EVENT_REJECTED); // require explicit warmup
            x->pending={qpc,0,swap,h.ThreadId,static_cast<uint32_t>(flags),static_cast<uint32_t>(sync),qpc>=x->config.qpc_measure_start,false,false};
            ++x->starts;x->active=true;
        }else{
            uint64_t result=0;
            if(!x->active||h.ThreadId!=x->thread||!checked_scalar(r,installed,Result,result)||result!=0||
               (!x->pending.measured&&qpc>=x->config.qpc_measure_start))return x->fail(OPM_EVENT_REJECTED);
            x->pending.stop=qpc;x->pairs.push_back(x->pending);++x->stops;x->active=false;
        }
        x->last_qpc=qpc;
        // Real pinned PresentData parser, not a substitute. Its internal decoder
        // sees our separately verified descriptor and scalar metadata only.
        x->parser->HandleDXGIEvent(&r);
        return x->collect();
    }catch(...){return x->fail(OPM_PARSER_MISMATCH);}
}

extern "C" uint32_t opti_pm_fixture_finish(OpmFixture* x,const OpmTerminal* t,OpmSummary* out) {
    if(!out)return OPM_INVALID;*out={};out->size=sizeof(*out);out->abi=OPM_ABI_VERSION;out->parser_overflows=OPM_UNKNOWN_U32;
    auto status=[&](uint32_t v){out->status=v;return v;};
    if(!x||GetCurrentThreadId()!=x->caller_thread||x->finished)return status(OPM_INVALID);x->finished=true;out->source_kind=x->config.source_kind;
    if(x->fault!=OPM_OK)return status(x->fault);
    if(!t||!same_terminal(x->config,*t)||!terminal_complete(*t)||x->active||x->starts!=x->stops||x->starts!=t->expected_start_count||
       x->stops!=t->expected_stop_count||x->pairs.empty()||!target_alive(x->target.h,x->config))return status(OPM_TERMINAL_UNKNOWN);
    try{
        if(x->collect()!=OPM_OK||x->parser->mCompletedCount!=0||x->parser->mReadyCount!=0)return status(OPM_PARSER_MISMATCH);
        uint32_t measured=0,warm=0,omitted=0;
        for(size_t i=0;i<x->pairs.size();++i){
            const auto& p=x->pairs[i];
            if(!p.matched){if(i!=0||p.measured)return status(OPM_PARSER_MISMATCH);++omitted;continue;}
            if(p.measured)++measured;else ++warm;
        }
        if(measured<2||warm==0||measured!=t->expected_measure_pairs||measured+warm+omitted!=x->pairs.size()||
           x->parser->GetNumOverflowedPresents()!=0||!target_alive(x->target.h,x->config))return status(OPM_PARSER_MISMATCH);
        out->matched_measure_pairs=measured;out->matched_warmup_pairs=warm;out->intentional_startup_omissions=omitted;out->parser_overflows=0;
        // The entire result is parser agreement on a fixture, not evidence that ETW was acquired or display occurred.
        return status(OPM_MATCHED_UNQUALIFIED);
    }catch(...){return status(OPM_PARSER_MISMATCH);}
}
extern "C" void opti_pm_fixture_destroy(OpmFixture* x){delete x;}
