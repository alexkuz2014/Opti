// Source-only WinSDK/hostfxr inspection. No arbitrary DLL loading, CLR, command or application launch.
#include "windows_ports.hpp"
#include <shlobj.h>
#include <knownfolders.h>
#include <array>
#include <cwchar>
#include <string>

#pragma comment(lib,"advapi32.lib")
#pragma comment(lib,"shell32.lib")
#pragma comment(lib,"ole32.lib")
#pragma comment(lib,"uuid.lib")

namespace opti::runtime_bootstrapper {
static_assert(sizeof(void*)==8 && sizeof(wchar_t)==2,"Native x64 Windows fixture only");

namespace {
Platform inspect_platform() noexcept {
    USHORT process=0,native=0;
    if (!IsWow64Process2(GetCurrentProcess(),&process,&native)) return Platform::Unknown;
    if (native!=IMAGE_FILE_MACHINE_AMD64 || process!=IMAGE_FILE_MACHINE_UNKNOWN) return Platform::Unsupported;
    // Deliberately narrow supported client OS proof: exact Windows 11 25H2 build, no guesses for
    // Win10/unknown builds/servicing editions or Arm emulation. The manifest declares Windows 10+.
    OSVERSIONINFOEXW os{}; os.dwOSVersionInfoSize=sizeof(os);
#pragma warning(push)
#pragma warning(disable:4996)
    const BOOL version_ok=GetVersionExW(reinterpret_cast<OSVERSIONINFOW*>(&os));
#pragma warning(pop)
    if (!version_ok) return Platform::Unknown;
    if (os.dwMajorVersion!=10 || os.dwMinorVersion!=0 || os.wProductType!=VER_NT_WORKSTATION ||
        os.dwBuildNumber!=26200) return Platform::Unknown;
    return Platform::SupportedNativeX64;
}

bool overrides_absent() noexcept {
    // Don't read, print, clear or mutate values. Any relevant override makes this narrow default-root
    // proof insufficient (including a deliberately set empty variable).
    constexpr const wchar_t* names[]={
        L"DOTNET_ROOT",L"DOTNET_ROOT_X64",L"DOTNET_ROOT(x86)",L"DOTNET_MULTILEVEL_LOOKUP",
        L"DOTNET_ROLL_FORWARD",L"DOTNET_ROLL_FORWARD_TO_PRERELEASE",L"DOTNET_ROLL_FORWARD_ON_NO_CANDIDATE_FX",
        L"DOTNET_ADDITIONAL_DEPS",L"DOTNET_SHARED_STORE",L"DOTNET_HOST_PATH",L"DOTNET_STARTUP_HOOKS",
        L"COREHOST_TRACE",L"COREHOST_TRACEFILE",L"COREHOST_TRACE_VERBOSITY",L"DOTNET_HOST_TRACE",
        L"DOTNET_HOST_TRACEFILE",L"DOTNET_HOST_TRACE_VERBOSITY"
    };
    for (auto name:names) {
        SetLastError(ERROR_SUCCESS);
        if (GetEnvironmentVariableW(name,nullptr,0)!=0 || GetLastError()!=ERROR_ENVVAR_NOT_FOUND) return false;
    }
    return true;
}

bool equal_ordinal(std::wstring_view a,std::wstring_view b) noexcept {
    if (a.empty() || b.empty() || a.size()>maximum_native_path || b.size()>maximum_native_path) return false;
    return CompareStringOrdinal(a.data(),static_cast<int>(a.size()),b.data(),static_cast<int>(b.size()),TRUE)==CSTR_EQUAL;
}
bool fixed_dos_local(std::wstring_view path) noexcept {
    // Narrow canonical lexical shape only, NOT full ACL/reparse/identity proof.
    if (path.size()<4 || path.size()>maximum_native_path || path[1]!=L':' || path[2]!=L'\\') return false;
    if ((path[0]<L'A' || path[0]>L'Z') && (path[0]<L'a' || path[0]>L'z')) return false;
    if (path.find_first_of(L"/:*?\x22<>|",3)!=std::wstring_view::npos || path.find(L"\\..")!=std::wstring_view::npos ||
        path.find(L"\\.")!=std::wstring_view::npos || path.find(L"\\\\",3)!=std::wstring_view::npos) return false;
    return true;
}
bool known_default_root(std::wstring& result) {
    PWSTR program_files=nullptr;
    HRESULT status=SHGetKnownFolderPath(FOLDERID_ProgramFilesX64,KF_FLAG_DONT_VERIFY,nullptr,&program_files);
    if (FAILED(status) || !program_files) { if (program_files) CoTaskMemFree(program_files); return false; }
    const auto length=wcsnlen_s(program_files,maximum_native_path+1);
    bool ok=length>3 && length<=maximum_native_path;
    if (ok) { result.assign(program_files,length); result+=L"\\dotnet"; }
    CoTaskMemFree(program_files);
    if (!ok || !fixed_dos_local(result)) { result.clear(); return false; }
    const wchar_t volume[]={result[0],L':',L'\\',L'\0'};
    return GetDriveTypeW(volume)==DRIVE_FIXED;
}
RootObservation inspect_root(std::wstring& root) {
    if (!known_default_root(root)) return RootObservation::Unknown;
    constexpr wchar_t key[]=L"SOFTWARE\\dotnet\\Setup\\InstalledVersions\\x64";
    std::array<wchar_t,maximum_native_path+1> value{};
    DWORD count=static_cast<DWORD>(sizeof(value)),type=0;
    const LSTATUS status=RegGetValueW(HKEY_LOCAL_MACHINE,key,L"InstallLocation",
        RRF_RT_REG_SZ|RRF_SUBKEY_WOW6464KEY,&type,value.data(),&count);
    DWORD attr=GetFileAttributesW(root.c_str()), error=attr==INVALID_FILE_ATTRIBUTES?GetLastError():ERROR_SUCCESS;
    if (status==ERROR_FILE_NOT_FOUND || status==ERROR_PATH_NOT_FOUND) {
        if (attr==INVALID_FILE_ATTRIBUTES && (error==ERROR_FILE_NOT_FOUND || error==ERROR_PATH_NOT_FOUND))
            return RootObservation::DefaultNotFound; // still not complete apphost Missing proof
        return RootObservation::Unknown;
    }
    if (status!=ERROR_SUCCESS || type!=REG_SZ || count<sizeof(wchar_t) || count>sizeof(value) || count%sizeof(wchar_t))
        return RootObservation::Unknown;
    const auto length=wcsnlen_s(value.data(),value.size());
    if (length==0 || length+1!=count/sizeof(wchar_t)) return RootObservation::Unknown;
    std::wstring_view registered{value.data(),length};
    if (!registered.empty() && registered.back()==L'\\') registered.remove_suffix(1);
    if (!fixed_dos_local(registered) || !equal_ordinal(registered,root)) return RootObservation::Conflicting;
    if (attr==INVALID_FILE_ATTRIBUTES || !(attr&FILE_ATTRIBUTE_DIRECTORY) || (attr&FILE_ATTRIBUTE_REPARSE_POINT))
        return RootObservation::Unknown;
    return RootObservation::RegisteredDefault;
}

// Independent minimal ABI declarations for the v10.0.16 hostfxr public exported contract (UTF-16, cdecl).
// No vendored runtime source or CLR. Only the exact framework-resolution export is considered.
struct InitParams { std::size_t size; const wchar_t* host_path; const wchar_t* dotnet_root; };
struct FxRow { std::size_t size; const wchar_t* name; const wchar_t* requested; const wchar_t* selected; const wchar_t* path; };
struct FxResult { std::size_t size,resolved_count; const FxRow* resolved; std::size_t unresolved_count; const FxRow* unresolved; };
using FxCallback=void(__cdecl*)(const FxResult*,void*);
using ResolveFn=std::int32_t(__cdecl*)(const wchar_t*,const InitParams*,FxCallback,void*);
static_assert(sizeof(InitParams)==24 && sizeof(FxRow)==40 && sizeof(FxResult)==40);

template<std::size_t N> bool copy_bounded(const wchar_t* source,std::array<wchar_t,N>& dest) noexcept {
    if (!source) return false;
    const auto n=wcsnlen_s(source,N);
    if (n==0 || n>=N) return false;
    for (std::size_t i=0;i<n;++i) dest[i]=source[i];
    dest[n]=0; return true;
}
// Fixed bound: the callback ABI is a trusted Microsoft module; this cannot make arbitrary pointers safe.
struct FxCopy {
    Framework name=Framework::Unknown;
    std::array<wchar_t,16> requested{}, selected{};
    std::array<wchar_t,maximum_native_path+1> path{};
};
struct FxCapture {
    bool called=false,valid=false;
    std::size_t resolved_count=0,unresolved_count=0;
    std::array<FxCopy,max_frameworks> rows{};
};
void __cdecl receive_fx(const FxResult* result,void* context) {
    auto& receipt=*static_cast<FxCapture*>(context);
    if (receipt.called) { receipt.valid=false; return; }
    receipt.called=true;
    if (!result || result->size!=sizeof(FxResult)) return;
    receipt.resolved_count=result->resolved_count; receipt.unresolved_count=result->unresolved_count;
    if (result->resolved_count!=max_frameworks || result->unresolved_count!=0 || !result->resolved || result->unresolved)
        return;
    for (std::size_t i=0;i<receipt.rows.size();++i) {
        const auto& row=result->resolved[i]; auto& copy=receipt.rows[i];
        std::array<wchar_t,64> name{};
        if (row.size!=sizeof(FxRow) || !copy_bounded(row.name,name) || !copy_bounded(row.requested,copy.requested) ||
            !copy_bounded(row.selected,copy.selected) || !copy_bounded(row.path,copy.path)) return;
        copy.name=framework_name(name.data());
        if (copy.name==Framework::Unknown) return;
    }
    receipt.valid=true;
}

bool exact_child_directory(std::wstring_view root,const FxCopy& row) {
    if (!stable_10(row.selected.data())) return false;
    std::wstring expected{root};
    expected+=L"\\shared\\";
    expected+=row.name==Framework::Core?L"Microsoft.NETCore.App":L"Microsoft.WindowsDesktop.App";
    expected+=L"\\"; expected+=row.selected.data();
    return fixed_dos_local(row.path.data()) && equal_ordinal(row.path.data(),expected);
}
} // namespace

LocalProbeReceipt inspect_standard_x64_registration() {
    // This separate fixture is also hard-off. The read-only native source remains inspectable.
    if (!native_hostfxr_available) return {};
    LocalProbeReceipt result{};
    result.platform=inspect_platform();
    result.no_relevant_environment_overrides=overrides_absent();
    if (result.platform!=Platform::SupportedNativeX64 || !result.no_relevant_environment_overrides) return result;
    std::wstring root;
    result.registration=inspect_root(root);
    return result;
}

// Not a callable production probe. A future separately reviewed trusted loader/config port must hold
// the authenticated system hostfxr module and canonical framework/root/file ancestor leases, pin
// an exact runtimeconfig from the authenticated FDD payload, ensure no relevant environment override,
// and guarantee the same actual payload selection. None of those inputs are minted in this experiment.
// In particular an arbitrary registered root, DLL, runtimeconfig, or path is NOT trusted by this code.
struct NativeHostCandidate {
    Platform platform=Platform::Unknown;
    std::optional<FrameworkVersion> candidate_core,candidate_desktop;
    // Even matching shape is never a qualified runtime observation in this slice.
    bool resolver_shape_matched=false;
};
NativeHostCandidate resolve_candidate_frameworks(HMODULE already_verified_hostfxr, const wchar_t* exact_leased_config,
    const wchar_t* exact_leased_host_path, bool independent_root_and_config_leases) {
    if (!native_hostfxr_available || !independent_root_and_config_leases) return {};
    const auto platform=inspect_platform();
    if (platform!=Platform::SupportedNativeX64 || !overrides_absent() || !already_verified_hostfxr ||
        !exact_leased_config || !exact_leased_host_path) return {};
    const auto config_len=wcsnlen_s(exact_leased_config,maximum_native_path+1);
    const auto host_len=wcsnlen_s(exact_leased_host_path,maximum_native_path+1);
    if(!config_len || config_len>maximum_native_path || !host_len || host_len>maximum_native_path ||
        !fixed_dos_local(std::wstring_view{exact_leased_config,config_len}) ||
        !fixed_dos_local(std::wstring_view{exact_leased_host_path,host_len})) return {};
    std::wstring root;
    if (inspect_root(root)!=RootObservation::RegisteredDefault) return {};
    const auto proc=GetProcAddress(already_verified_hostfxr,"hostfxr_resolve_frameworks_for_runtime_config");
    if (!proc) return {};
    const auto resolve=reinterpret_cast<ResolveFn>(proc);
    const InitParams parameters{sizeof(InitParams),exact_leased_host_path,root.c_str()};
    FxCapture capture{};
    const auto status=resolve(exact_leased_config,&parameters,receive_fx,&capture);
    std::array<FrameworkReceipt,max_frameworks> rows{};
    if (capture.valid)
        for (std::size_t i=0;i<rows.size();++i)
            rows[i]={capture.rows[i].name,capture.rows[i].requested.data(),capture.rows[i].selected.data(),
                exact_child_directory(root,capture.rows[i])};
    const auto candidate=finish_resolution(platform,true,true,status,capture.called&&capture.valid,
        capture.resolved_count,capture.unresolved_count,rows);
    if (!candidate.lookup_complete) return {platform,{},{},false};
    return {platform,candidate.selected_core,candidate.selected_desktop,true};
}
} // namespace opti::runtime_bootstrapper
