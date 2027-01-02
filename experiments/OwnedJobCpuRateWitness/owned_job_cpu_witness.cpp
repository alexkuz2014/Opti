#include "owned_job_cpu_witness.hpp"
#include <algorithm>
#include <cmath>

namespace opti::owned_job_cpu {
namespace {
constexpr std::uint64_t ms=10000, sec=1000*ms;
bool admitted(const Snapshot& s) {
    auto i=s.identity;
    return i.job && i.worker && i.worker_birth && i.protected_role && i.protected_birth && i.worker!=i.protected_role &&
        s.worker_alive && s.protected_alive && s.fixed_image_same && s.account_session_same &&
        s.exact_worker_in_job && s.protected_excluded && s.active_job_members==1;
}
std::optional<Measurement> checked(const std::optional<Window>& o) {
    if(!o) return {};
    auto w=*o;
    if(w.elapsed<1900*ms || w.elapsed>2200*ms || w.cpu_after<=w.cpu_before || w.units_after<=w.units_before ||
       w.heartbeat_samples!=40 || w.deadline_misses>w.heartbeat_samples || w.heartbeat_p95>w.heartbeat_max ||
       w.heartbeat_max>w.elapsed || w.cpu_after-w.cpu_before>w.elapsed+w.elapsed/10 ||
       w.units_after-w.units_before>1000000000ULL) return {};
    return Measurement{w.elapsed,w.cpu_after-w.cpu_before,w.units_after-w.units_before,w.heartbeat_p95,w.heartbeat_max,w.heartbeat_samples,w.deadline_misses,w.cpu_before,w.cpu_after,w.units_before,w.units_after};
}
// Deliberate presentation margins, not statistical significance or hard-cap guarantees.
Outcome compare(const Measurement& b,const Measurement& a,const Measurement& r) {
    auto near=[](std::uint64_t x,std::uint64_t y){return double(x)/y>=.95&&double(x)/y<=1.05;};
    if(a.cpu_before<b.cpu_after || a.units_before<b.units_after || r.cpu_before<a.cpu_after || r.units_before<a.units_after ||
       !near(a.elapsed,b.elapsed)||!near(r.elapsed,b.elapsed)) return Outcome::RestoredNoComparableEvidence;
    const double b_rate=double(b.cpu)/b.elapsed, a_rate=double(a.cpu)/a.elapsed, r_rate=double(r.cpu)/r.elapsed;
    const double b_eff=double(b.units)/b.cpu, a_eff=double(a.units)/a.cpu, r_eff=double(r.units)/r.cpu;
    if(b_rate<.5 || r_rate<.8*b_rate || r_rate>1.2*b_rate || a_eff<.60*b_eff || a_eff>1.50*b_eff ||
       r_eff<.60*b_eff || r_eff>1.50*b_eff) return Outcome::RestoredNoComparableEvidence;
    if(a.heartbeat_p95>b.heartbeat_p95+5*ms || a.heartbeat_max>b.heartbeat_max+10*ms ||
       a.deadline_misses>b.deadline_misses) return Outcome::RestoredProtectedGuardFailed;
    return a_rate<=.70*b_rate ? Outcome::RestoredMeasuredRelief : Outcome::RestoredNoClearEffect;
}
}
Receipt Witness::RunOnce(Port& port) {
    if(used_) { Receipt r; r.outcome=Outcome::AlreadyUsed; return r; }
    used_=true;
    Receipt out;
    auto read=[&]() -> std::optional<Snapshot> { ++out.read_attempts; try{return port.Read();}catch(...){return {};} };
    bool custody_failed=false;
    auto measure=[&]() -> std::optional<Measurement> {
        try {auto row=port.Measure();if(row.custody_failed)custody_failed=true;return custody_failed?std::nullopt:checked(row.window);}
        catch(...) {custody_failed=true;return {};}
    };
    auto set=[&](Rate r){try{return port.ChangeRate(r);}catch(...){return false;}};
    auto run=[&]() -> Outcome {
        auto first=read();
        if(!first||!admitted(*first)||first->rate!=original) return Outcome::Refused;
        auto exact=[&](Rate rate){auto s=read();return s&&admitted(*s)&&s->identity==first->identity&&s->rate==rate;};
        out.before=measure();
        if(custody_failed||!exact(original)||!out.before) return Outcome::Refused;
        // One apply attempt. If unknown/different afterward, never reacquire authority.
        ++out.apply_attempts;
        if(!set(capped)||!exact(capped)) return Outcome::ApplyUnconfirmed;
        out.applied_readback=true;
        out.during=measure();
        // A missing measurement alone does not establish drift; independent exact
        // held readback may still authorize the one restoration. Unknown/different
        // custody or policy instead retires authority permanently.
        if(custody_failed||!exact(capped)) return Outcome::OwnershipLost;
        ++out.restore_attempts;
        if(!set(original)||!exact(original)) return Outcome::RestoreUnconfirmed;
        out.original_readback=true;
        if(!out.during) return Outcome::RestoredNoComparableEvidence;
        out.after=measure();
        if(custody_failed||!exact(original)) return Outcome::OwnershipLost;
        if(!out.after) return Outcome::RestoredNoComparableEvidence;
        // No counter/progress epoch reset between the three windows.
        return compare(*out.before,*out.during,*out.after);
    };
    try {out.outcome=run();} catch(...) {out.outcome=Outcome::OwnershipLost;}
    ++out.retirement_attempts;
    try{out.cleanup=port.Retire();}catch(...){out.cleanup=false;}
    if(!out.cleanup) out.outcome=Outcome::CleanupUnconfirmed;
    return out;
}
}
