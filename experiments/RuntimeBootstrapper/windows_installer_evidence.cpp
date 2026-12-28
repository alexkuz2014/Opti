// Fixed vendor transport + verification research. Not a staging or process launch implementation.
// Gates are literal false; this source never becomes an installer/relay merely by compiling it.
#include "windows_ports.hpp"
#include <winhttp.h>
#include <bcrypt.h>
#include <wincrypt.h>
#include <wintrust.h>
#include <softpub.h>
#include <array>
#include <cwchar>
#include <new>
#include <string_view>

#pragma comment(lib,"winhttp.lib")
#pragma comment(lib,"bcrypt.lib")
#pragma comment(lib,"wintrust.lib")
#pragma comment(lib,"crypt32.lib")

namespace opti::runtime_bootstrapper {
namespace {
constexpr DWORD io_ms=5000;
constexpr ULONGLONG transfer_deadline_ms=600000;
constexpr std::size_t chunk_bytes=64*1024;
static_assert(desktop_x64_pin.sha512.size()==128);

class HttpHandle {
    HINTERNET value_{};
public:
    explicit HttpHandle(HINTERNET value) noexcept:value_(value){}
    ~HttpHandle(){if(value_) WinHttpCloseHandle(value_);}
    HttpHandle(const HttpHandle&)=delete; HttpHandle& operator=(const HttpHandle&)=delete;
    HINTERNET get() const noexcept{return value_;}
};
class Sha512 {
    BCRYPT_ALG_HANDLE algorithm_{};
    BCRYPT_HASH_HANDLE hash_{};
    std::vector<std::uint8_t> object_;
public:
    Sha512()=default;
    Sha512(const Sha512&)=delete; Sha512& operator=(const Sha512&)=delete;
    bool initialize() {
        DWORD bytes=0,object_length=0,digest_length=0;
        if (BCryptOpenAlgorithmProvider(&algorithm_,BCRYPT_SHA512_ALGORITHM,nullptr,0)<0 ||
            BCryptGetProperty(algorithm_,BCRYPT_OBJECT_LENGTH,reinterpret_cast<PUCHAR>(&object_length),sizeof(object_length),&bytes,0)<0 ||
            bytes!=sizeof(object_length) || !object_length || object_length>chunk_bytes ||
            BCryptGetProperty(algorithm_,BCRYPT_HASH_LENGTH,reinterpret_cast<PUCHAR>(&digest_length),sizeof(digest_length),&bytes,0)<0 ||
            bytes!=sizeof(digest_length) || digest_length!=64) return false;
        object_.resize(object_length);
        return BCryptCreateHash(algorithm_,&hash_,object_.data(),object_length,nullptr,0,0)>=0;
    }
    bool append(std::uint8_t* data,DWORD count) {
        return hash_ && data && count && count<=chunk_bytes && BCryptHashData(hash_,data,count,0)>=0;
    }
    bool exact_digest() {
        std::array<std::uint8_t,64> digest{};
        if (!hash_ || BCryptFinishHash(hash_,digest.data(),static_cast<ULONG>(digest.size()),0)<0) return false;
        constexpr char hex[]="0123456789abcdef";
        unsigned diff=0;
        for(std::size_t i=0;i<digest.size();++i) {
            diff|=static_cast<unsigned char>(hex[digest[i]>>4]^desktop_x64_pin.sha512[i*2]);
            diff|=static_cast<unsigned char>(hex[digest[i]&15]^desktop_x64_pin.sha512[i*2+1]);
        }
        return diff==0;
    }
    ~Sha512(){if(hash_) BCryptDestroyHash(hash_);if(algorithm_) BCryptCloseAlgorithmProvider(algorithm_,0);}
};
enum class HeaderState { Missing, Valid, Invalid };
HeaderState single_text_header(HINTERNET request,DWORD query,std::array<wchar_t,32>& text) noexcept {
    DWORD bytes=static_cast<DWORD>(sizeof(text)),index=0;
    if (!WinHttpQueryHeaders(request,query,WINHTTP_HEADER_NAME_BY_INDEX,text.data(),&bytes,&index))
        return GetLastError()==ERROR_WINHTTP_HEADER_NOT_FOUND?HeaderState::Missing:HeaderState::Invalid;
    if (bytes>=sizeof(text) || bytes%sizeof(wchar_t) || wcsnlen_s(text.data(),text.size())!=bytes/sizeof(wchar_t))
        return HeaderState::Invalid;
    // Explicitly refuse a second header of the same name; coalesced comma values also fail decimal parsing.
    DWORD extra=0;
    if (WinHttpQueryHeaders(request,query,WINHTTP_HEADER_NAME_BY_INDEX,nullptr,&extra,&index) ||
        GetLastError()!=ERROR_WINHTTP_HEADER_NOT_FOUND) return HeaderState::Invalid;
    return HeaderState::Valid;
}
bool before_deadline(ULONGLONG start,const WorkerProgress& p) noexcept {
    return !p.cancel.load(std::memory_order_acquire) && GetTickCount64()-start<transfer_deadline_ms;
}
TransferOutcome failed_http() noexcept {
    const auto code=GetLastError();
    return code==ERROR_WINHTTP_NAME_NOT_RESOLVED || code==ERROR_WINHTTP_CANNOT_CONNECT ||
        code==ERROR_WINHTTP_CONNECTION_ERROR || code==ERROR_WINHTTP_TIMEOUT
        ? TransferOutcome::Offline:TransferOutcome::Failed;
}

TransferOutcome fetch(WorkerProgress& progress,std::vector<std::uint8_t>& memory) {
    const auto start=GetTickCount64();
    if (!before_deadline(start,progress)) return TransferOutcome::Cancelled;
    // Respect Windows proxy policy; no user-supplied URL, alternate mirror or challenge credential.
    HttpHandle session{WinHttpOpen(L"Opti Runtime Preparation",WINHTTP_ACCESS_TYPE_DEFAULT_PROXY,
        WINHTTP_NO_PROXY_NAME,WINHTTP_NO_PROXY_BYPASS,0)};
    if (!session.get()) return failed_http();
    DWORD one_connect_attempt=1;
    if (!WinHttpSetTimeouts(session.get(),io_ms,io_ms,io_ms,io_ms) ||
        !WinHttpSetOption(session.get(),WINHTTP_OPTION_CONNECT_RETRIES,&one_connect_attempt,sizeof(one_connect_attempt)))
        return TransferOutcome::Failed;
    HttpHandle connection{WinHttpConnect(session.get(),desktop_x64_host.data(),INTERNET_DEFAULT_HTTPS_PORT,0)};
    if (!connection.get()) return failed_http();
    LPCWSTR accept[]={L"application/octet-stream",L"*/*",nullptr};
    HttpHandle request{WinHttpOpenRequest(connection.get(),L"GET",desktop_x64_path.data(),nullptr,WINHTTP_NO_REFERER,
        accept,WINHTTP_FLAG_SECURE)};
    if (!request.get()) return TransferOutcome::Failed;
    DWORD no_redirect=WINHTTP_OPTION_REDIRECT_POLICY_NEVER;
    DWORD disabled=WINHTTP_DISABLE_REDIRECTS|WINHTTP_DISABLE_COOKIES|WINHTTP_DISABLE_AUTHENTICATION;
    DWORD no_auto_logon=WINHTTP_AUTOLOGON_SECURITY_LEVEL_HIGH;
    DWORD revocation=WINHTTP_ENABLE_SSL_REVOCATION;
    // Do not change certificate-ignore/security flags, proxy configuration or Windows trust policy.
    if (!WinHttpSetOption(request.get(),WINHTTP_OPTION_REDIRECT_POLICY,&no_redirect,sizeof(no_redirect)) ||
        !WinHttpSetOption(request.get(),WINHTTP_OPTION_DISABLE_FEATURE,&disabled,sizeof(disabled)) ||
        !WinHttpSetOption(request.get(),WINHTTP_OPTION_AUTOLOGON_POLICY,&no_auto_logon,sizeof(no_auto_logon)) ||
        !WinHttpSetOption(request.get(),WINHTTP_OPTION_ENABLE_FEATURE,&revocation,sizeof(revocation)))
        return TransferOutcome::Failed;
    if (!before_deadline(start,progress)) return TransferOutcome::Cancelled;
    if (!WinHttpSendRequest(request.get(),WINHTTP_NO_ADDITIONAL_HEADERS,0,WINHTTP_NO_REQUEST_DATA,0,0,0) ||
        !WinHttpReceiveResponse(request.get(),nullptr)) return failed_http();
    DWORD status=0,size=sizeof(status);
    if (!WinHttpQueryHeaders(request.get(),WINHTTP_QUERY_STATUS_CODE|WINHTTP_QUERY_FLAG_NUMBER,WINHTTP_HEADER_NAME_BY_INDEX,
        &status,&size,WINHTTP_NO_HEADER_INDEX) || status!=200 || size!=sizeof(status)) return TransferOutcome::Failed;
    std::array<wchar_t,32> header{};
    const auto length_state=single_text_header(request.get(),WINHTTP_QUERY_CONTENT_LENGTH,header);
    std::optional<std::uint64_t> total;
    if (length_state==HeaderState::Invalid) return TransferOutcome::Failed;
    if (length_state==HeaderState::Valid) {
        total=content_length(header.data()); if (!total) return TransferOutcome::Failed;
    }
    header={};
    const auto encoding=single_text_header(request.get(),WINHTTP_QUERY_CONTENT_ENCODING,header);
    if (encoding==HeaderState::Invalid || (encoding==HeaderState::Valid && std::wstring_view{header.data()}!=L"identity"))
        return TransferOutcome::Failed;
    TransferLedger ledger;
    if (!ledger.begin(total)) return TransferOutcome::Failed;
    // Bounded in-memory receipt only. No path, temp file, staging, executable, or launch.
    // Reserve fixed capacity so variable-length vector growth cannot inflate the 256 MiB data cap.
    memory.reserve(static_cast<std::size_t>(total.value_or(max_installer_bytes)));
    Sha512 hash;
    if (!hash.initialize()) return TransferOutcome::Failed;
    progress.total.store(total.value_or(0),std::memory_order_release);
    std::array<std::uint8_t,chunk_bytes> buffer{};
    for (;;) {
        if (!before_deadline(start,progress)) return progress.cancel.load()?TransferOutcome::Cancelled:TransferOutcome::Failed;
        DWORD got=0;
        if (!WinHttpReadData(request.get(),buffer.data(),static_cast<DWORD>(buffer.size()),&got)) return failed_http();
        if (!before_deadline(start,progress)) return progress.cancel.load()?TransferOutcome::Cancelled:TransferOutcome::Failed;
        if (got==0) break;
        if (got>buffer.size() || !ledger.receive(got) || !hash.append(buffer.data(),got)) return TransferOutcome::Failed;
        memory.insert(memory.end(),buffer.begin(),buffer.begin()+got);
        progress.received.store(ledger.received(),std::memory_order_release);
    }
    if (progress.cancel.load(std::memory_order_acquire)) return TransferOutcome::Cancelled;
    if (!plausible_length(ledger.received()) || (total && *total!=ledger.received())) return TransferOutcome::Failed;
    if (!ledger.complete(hash.exact_digest()) || memory.size()!=ledger.received()) return TransferOutcome::HashMismatch;
    return TransferOutcome::HashMatchedOnly; // deliberately NOT verifying installer/attachment/execution
}

class FileHandle {
    HANDLE value_=INVALID_HANDLE_VALUE;
public:
    explicit FileHandle(HANDLE value) noexcept:value_(value){}
    ~FileHandle(){if(value_!=INVALID_HANDLE_VALUE) CloseHandle(value_);}
    FileHandle(const FileHandle&)=delete; FileHandle& operator=(const FileHandle&)=delete;
    HANDLE get() const noexcept{return value_;}
};
bool same_file(HANDLE a,HANDLE b) noexcept {
    BY_HANDLE_FILE_INFORMATION x{},y{};
    if (!GetFileInformationByHandle(a,&x) || !GetFileInformationByHandle(b,&y)) return false;
    constexpr DWORD unsupported=FILE_ATTRIBUTE_REPARSE_POINT|FILE_ATTRIBUTE_DIRECTORY|FILE_ATTRIBUTE_DEVICE;
    return (x.dwFileAttributes&unsupported)==0 && (y.dwFileAttributes&unsupported)==0 &&
        x.nNumberOfLinks==1 && y.nNumberOfLinks==1 &&
        x.dwVolumeSerialNumber==y.dwVolumeSerialNumber && x.nFileIndexHigh==y.nFileIndexHigh &&
        x.nFileIndexLow==y.nFileIndexLow && x.nFileSizeHigh==y.nFileSizeHigh && x.nFileSizeLow==y.nFileSizeLow;
}
bool fixed_installer_path(const wchar_t* path) noexcept {
    if (!path) return false;
    const auto n=wcsnlen_s(path,maximum_native_path+1);
    if(n<4 || n>maximum_native_path) return false;
    const std::wstring_view name{path,n};
    constexpr std::wstring_view suffix=L"\\windowsdesktop-runtime-10.0.16-win-x64.exe";
    if(name.size()<=suffix.size() || name.substr(name.size()-suffix.size())!=suffix ||
        name[1]!=L':' || name[2]!=L'\\' || name.find(L"\\.")!=std::wstring_view::npos ||
        name.find_first_of(L"/:*?\x22<>|",3)!=std::wstring_view::npos) return false;
    const wchar_t volume[]={path[0],L':',L'\\',L'\0'};
    return GetDriveTypeW(volume)==DRIVE_FIXED;
}
bool file_sha512(HANDLE file) {
    LARGE_INTEGER size{},zero{};
    if(GetFileType(file)!=FILE_TYPE_DISK || !GetFileSizeEx(file,&size) || size.QuadPart<=0 ||
        !plausible_length(static_cast<std::uint64_t>(size.QuadPart)) || !SetFilePointerEx(file,zero,nullptr,FILE_BEGIN))
        return false;
    Sha512 hash; if(!hash.initialize()) return false;
    std::array<std::uint8_t,chunk_bytes> buffer{};
    std::uint64_t total=0;
    for(;;) {
        DWORD got=0;
        if(!ReadFile(file,buffer.data(),static_cast<DWORD>(buffer.size()),&got,nullptr)) return false;
        if(!got) break;
        if(got>buffer.size() || got>static_cast<std::uint64_t>(size.QuadPart)-total || !hash.append(buffer.data(),got))
            return false;
        total+=got;
    }
    return total==static_cast<std::uint64_t>(size.QuadPart)&&hash.exact_digest();
}
bool publisher_attribute(PCCERT_CONTEXT leaf,LPCSTR oid) noexcept {
    std::array<wchar_t,128> value{};
    const auto n=CertGetNameStringW(leaf,CERT_NAME_ATTR_TYPE,0,const_cast<LPSTR>(oid),
        value.data(),static_cast<DWORD>(value.size()));
    constexpr std::wstring_view expected=L"Microsoft Corporation";
    return n==expected.size()+1 && std::wstring_view{value.data(),n-1}==expected;
}
bool verified_microsoft_publisher(HANDLE file,const wchar_t* path) noexcept {
    WINTRUST_FILE_INFO info{}; info.cbStruct=sizeof(info); info.pcwszFilePath=path; info.hFile=file;
    WINTRUST_DATA trust{}; trust.cbStruct=sizeof(trust); trust.dwUIChoice=WTD_UI_NONE; trust.fdwRevocationChecks=WTD_REVOKE_WHOLECHAIN;
    trust.dwUnionChoice=WTD_CHOICE_FILE; trust.pFile=&info; trust.dwStateAction=WTD_STATEACTION_VERIFY;
    trust.dwProvFlags=WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT;
    GUID action=WINTRUST_ACTION_GENERIC_VERIFY_V2;
    const auto verified=WinVerifyTrust(reinterpret_cast<HWND>(INVALID_HANDLE_VALUE),&action,&trust);
    bool publisher=false;
    if(verified==ERROR_SUCCESS && trust.hWVTStateData) {
        const auto data=WTHelperProvDataFromStateData(trust.hWVTStateData);
        const auto signer=data?WTHelperGetProvSignerFromChain(data,0,FALSE,0):nullptr;
        const auto cert=signer?WTHelperGetProvCertFromChain(signer,0):nullptr;
        if(cert && cert->pCert && !cert->fTestCert && !cert->fSelfSigned &&
            signer->dwError==ERROR_SUCCESS && cert->dwError==ERROR_SUCCESS)
            publisher=publisher_attribute(cert->pCert,szOID_COMMON_NAME)&&publisher_attribute(cert->pCert,szOID_ORGANIZATION_NAME);
    }
    if(trust.hWVTStateData) {
        trust.dwStateAction=WTD_STATEACTION_CLOSE;
        if(WinVerifyTrust(reinterpret_cast<HWND>(INVALID_HANDLE_VALUE),&action,&trust)!=ERROR_SUCCESS) publisher=false;
    }
    return publisher;
}
} // namespace

TransferOutcome download_to_memory(const Model& consent,WorkerProgress& progress,std::vector<std::uint8_t>& bytes) {
    if(!native_download_available || !native_activation_available) return TransferOutcome::GateClosed;
    // The future owner must freeze the accepted model for the entire worker lifetime.
    if(consent.state()!=State::Downloading) return TransferOutcome::NoConsent;
    // One session only. A stale/duplicate worker cannot overwrite another session's result.
    const auto claim=progress.claim_start();
    if(claim!=WorkerClaim::Started)
        return claim==WorkerClaim::CancelledBeforeStart?TransferOutcome::Cancelled:TransferOutcome::NoConsent;
    if(!bytes.empty()) {
        if(!progress.try_publish(WorkerState::Failed)) progress.acknowledge_cancel();
        return TransferOutcome::NoConsent;
    }
    std::vector<std::uint8_t> private_memory;
    TransferOutcome result=TransferOutcome::Failed;
    try { result=fetch(progress,private_memory); }
    catch(const std::bad_alloc&) { result=TransferOutcome::Failed; }
    if(progress.cancel.load(std::memory_order_acquire)) result=TransferOutcome::Cancelled;
    if(result==TransferOutcome::HashMatchedOnly) bytes.swap(private_memory);
    const auto terminal=result==TransferOutcome::HashMatchedOnly?WorkerState::HashMatched:
        result==TransferOutcome::Cancelled?WorkerState::Cancelled:WorkerState::Failed;
    // Serialize the terminal receipt against an accepted cancellation. If cancel won, discard bytes
    // before acknowledgement; owner joins this worker before retaining/using any result.
    if(!progress.try_publish(terminal)) {
        if(result==TransferOutcome::HashMatchedOnly) bytes.swap(private_memory);
        return progress.acknowledge_cancel()?TransferOutcome::Cancelled:TransferOutcome::Failed;
    }
    return result;
}

VerificationOutcome verify_candidate_held_installer(HANDLE held,const wchar_t* path) {
    // Requires explicit independent protected-staging/attachment review and separate consent
    // implementation before use. Current false gate prevents all file/trust calls.
    if(!native_install_available || !native_activation_available) return VerificationOutcome::GateClosed;
    if(!held || held==INVALID_HANDLE_VALUE || !fixed_installer_path(path)) return VerificationOutcome::InvalidFile;
    // Re-open read-only, deny sharing write/delete, no reparse traversal at the final component.
    // This alone does NOT prove ancestor protection, ACL, same-handle lease across UAC/launch or attachment policy.
    FileHandle path_file{CreateFileW(path,GENERIC_READ,FILE_SHARE_READ,nullptr,OPEN_EXISTING,
        FILE_FLAG_OPEN_REPARSE_POINT|FILE_FLAG_SEQUENTIAL_SCAN,nullptr)};
    if(path_file.get()==INVALID_HANDLE_VALUE || !same_file(held,path_file.get())) return VerificationOutcome::InvalidFile;
    try {
        if(!file_sha512(held)) return VerificationOutcome::HashMismatch;
        if(!verified_microsoft_publisher(held,path)) return VerificationOutcome::Untrusted;
        // Re-hash and compare identity after trust; still no authoritative execution lease or attachment proof.
        if(!file_sha512(held) || !same_file(held,path_file.get())) return VerificationOutcome::InvalidFile;
    } catch(const std::bad_alloc&) { return VerificationOutcome::InvalidFile; }
    return VerificationOutcome::CandidateHashAndPublisherOnly;
}
} // namespace opti::runtime_bootstrapper
