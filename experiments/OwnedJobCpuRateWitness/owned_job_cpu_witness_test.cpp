#include "owned_job_cpu_witness.hpp"
#include <iostream>
#include <stdexcept>
#include <vector>
using namespace opti::owned_job_cpu;
namespace {
int checks=0;
void check(bool v){++checks;if(!v)throw std::runtime_error("owned witness contract");}
struct Fake final:Port {
    Snapshot state{{17,21,31,44,55},original,true,true,true,true,true,true,1};
    int reads=0, measures=0, sets=0, retires=0, fail_read=0, drift_read=0, fail_set=0, fail_measure=0;
    bool retire_ok=true, custody_lost=false, counter_reset=false, wrong_members=false, wrong_identity=false, throw_measure=false, bad_protected=false,
        no_effect=false, zero_work=false, noncomparable=false, zero_cpu=false, throw_set=false, clamp=false;
    std::vector<Rate> written;
    std::optional<Snapshot> Read()override{
        ++reads;if(reads==fail_read)return {};
        if(reads==drift_read){auto s=state;s.rate={5,700};return s;}
        auto s=state;if(wrong_members)s.active_job_members=2;if(wrong_identity&&reads>1)s.identity.worker_birth++;
        return s;
    }
    bool ChangeRate(Rate r)override{
        ++sets;written.push_back(r);if(throw_set)throw 1;
        if(sets==fail_set)return false;
        state.rate=clamp?Rate{5,600}:r;return true;
    }
    MeasurementRead Measure()override{
        ++measures;if(measures==fail_measure){if(throw_measure)throw 1;return {{},custody_lost};}
        const bool active=state.rate==capped;
        std::uint64_t cpu=active&&!no_effect?6000000:18000000;
        if(zero_cpu&&active)cpu=0;
        std::uint64_t units=cpu/100;if(zero_work&&active)units=0;
        auto offset=counter_reset&&active?0ULL:std::uint64_t(measures)*100000000;
        return {Window{noncomparable&&active?22000000ULL:20000000ULL,offset,offset+cpu,offset,offset+units,
            bad_protected&&active?100000ULL:10000ULL,bad_protected&&active?200000ULL:30000ULL,
            40,bad_protected&&active?1U:0U},false};
    }
    bool Retire()override{++retires;return retire_ok;}
};
void verify(Fake& f,Outcome expected,int apply,int restore){Witness w;auto r=w.RunOnce(f);check(r.outcome==expected);check(r.apply_attempts==static_cast<std::uint32_t>(apply));check(r.restore_attempts==static_cast<std::uint32_t>(restore));check(r.retirement_attempts==1);check(f.retires==1);check(f.sets==apply+restore);check(!r.CanAuthorizeProduction&&!r.CanClaimGameFps&&!r.CanClaimForeignQuality&&!r.CanClaimNamespaceDurability&&!r.CanClaimAtomicCas&&!r.CanClaimMembershipReversible&&!r.CanClaimNativeProof);if(apply)check(f.written.front()==capped);if(restore)check(f.written.back()==original);auto second=w.RunOnce(f);check(second.outcome==Outcome::AlreadyUsed);check(f.retires==1);}
}
int main(){try{
    {Fake f;verify(f,Outcome::RestoredMeasuredRelief,1,1);}
    {Fake f;f.no_effect=true;verify(f,Outcome::RestoredNoClearEffect,1,1);}
    {Fake f;f.bad_protected=true;verify(f,Outcome::RestoredProtectedGuardFailed,1,1);}
    {Fake f;f.noncomparable=true;verify(f,Outcome::RestoredNoComparableEvidence,1,1);}
    {Fake f;f.zero_work=true;verify(f,Outcome::RestoredNoComparableEvidence,1,1);}
    {Fake f;f.zero_cpu=true;verify(f,Outcome::RestoredNoComparableEvidence,1,1);}
    {Fake f;f.fail_measure=2;verify(f,Outcome::RestoredNoComparableEvidence,1,1);}
    {Fake f;f.fail_measure=2;f.throw_measure=true;verify(f,Outcome::OwnershipLost,1,0);}
    {Fake f;f.fail_measure=2;f.custody_lost=true;verify(f,Outcome::OwnershipLost,1,0);}
    {Fake f;f.counter_reset=true;verify(f,Outcome::RestoredNoComparableEvidence,1,1);}
    {Fake f;f.fail_measure=3;verify(f,Outcome::RestoredNoComparableEvidence,1,1);}
    {Fake f;f.fail_measure=1;verify(f,Outcome::Refused,0,0);}
    {Fake f;f.wrong_members=true;verify(f,Outcome::Refused,0,0);}
    {Fake f;f.wrong_identity=true;verify(f,Outcome::Refused,0,0);}
    {Fake f;f.state.protected_excluded=false;verify(f,Outcome::Refused,0,0);}
    {Fake f;f.state.fixed_image_same=false;verify(f,Outcome::Refused,0,0);}
    {Fake f;f.state.rate=capped;verify(f,Outcome::Refused,0,0);}
    {Fake f;f.fail_set=1;verify(f,Outcome::ApplyUnconfirmed,1,0);}
    {Fake f;f.throw_set=true;verify(f,Outcome::ApplyUnconfirmed,1,0);}
    {Fake f;f.clamp=true;verify(f,Outcome::ApplyUnconfirmed,1,0);}
    {Fake f;f.fail_read=3;verify(f,Outcome::ApplyUnconfirmed,1,0);}
    {Fake f;f.drift_read=3;verify(f,Outcome::ApplyUnconfirmed,1,0);}
    {Fake f;f.fail_read=4;verify(f,Outcome::OwnershipLost,1,0);}
    {Fake f;f.drift_read=4;verify(f,Outcome::OwnershipLost,1,0);}
    {Fake f;f.fail_set=2;verify(f,Outcome::RestoreUnconfirmed,1,1);}
    {Fake f;f.fail_read=5;verify(f,Outcome::RestoreUnconfirmed,1,1);}
    {Fake f;f.drift_read=5;verify(f,Outcome::RestoreUnconfirmed,1,1);}
    {Fake f;f.drift_read=6;verify(f,Outcome::OwnershipLost,1,1);}
    {Fake f;f.retire_ok=false;verify(f,Outcome::CleanupUnconfirmed,1,1);}
    std::cout<<"OWNED_JOB_CPU_CONTRACT checks="<<checks<<" native=0 production=0 fps=0\n";return 0;
}catch(...){std::cout<<"OWNED_JOB_CPU_CONTRACT failed checks="<<checks<<"\n";return 1;}}
