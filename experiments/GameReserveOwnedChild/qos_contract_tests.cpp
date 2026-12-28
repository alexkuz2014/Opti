#include "qos_contract.hpp"
#include <array>
#include <cstdlib>
#include <cstdio>
using namespace opti::owned_qos;
namespace {
unsigned assertions{};
#define CHECK(x) do { ++assertions; if(!(x)) { std::fprintf(stderr,"contract check failed at line %d\n",__LINE__); std::exit(1); } } while(false)
constexpr Call ok{CallStatus::ok,true,0};
enum class Fault { none, no_original, denied, cancel_before_write, cancel_after_write, apply_fails_after_write,
    applied_read_missing, applied_read_mismatch, restore_fails, restore_read_missing, restore_read_mismatch, identity_lost_after_write };
template<class T> struct Fake {
    T original{}, state{};
    Fault fault{};
    unsigned reads{}, writes{}, restore_writes{}, restore_reads{};
    std::array<unsigned,5> order{}; unsigned events{};
    bool cancelled{}, identity_lost{};
    Fake(T value, Fault f = Fault::none) noexcept : original(value), state(value), fault(f) {}
    CallStatus forward_status() const noexcept { return identity_lost ? CallStatus::identity_lost : cancelled ? CallStatus::cancelled : CallStatus::ok; }
    Read<T> read(Phase phase) noexcept {
        ++reads; if(events<order.size()) order[events++]=phase==Phase::restore?5: writes?3:1;
        if(identity_lost)return {{CallStatus::identity_lost,false,0},{}};
        if(phase==Phase::restore) {
            ++restore_reads;
            if(fault==Fault::restore_read_missing)return {{CallStatus::failed,true,1},{}};
            if(fault==Fault::restore_read_mismatch)return {ok,propose(original).value};
        } else {
            if(cancelled)return {{CallStatus::cancelled,false,0},{}};
            if(!writes && fault==Fault::no_original)return {{CallStatus::unsupported,true,50},{}};
            if(!writes && fault==Fault::denied)return {{CallStatus::denied,true,5},{}};
            if(writes && fault==Fault::applied_read_missing)return {{CallStatus::failed,true,1},{}};
            if(writes && fault==Fault::applied_read_mismatch)return {ok,original};
        }
        return {ok,state};
    }
    Call write(T value,Phase phase) noexcept {
        if(events<order.size())order[events++]=phase==Phase::restore?4:2;
        if(identity_lost)return {CallStatus::identity_lost,false,0};
        if(phase==Phase::forward) {
            if(fault==Fault::cancel_before_write) {cancelled=true;return {CallStatus::cancelled,false,0};}
            ++writes;state=value;
            if(fault==Fault::cancel_after_write)cancelled=true;
            if(fault==Fault::identity_lost_after_write){identity_lost=true;return {CallStatus::identity_lost,true,0};}
            if(fault==Fault::apply_fails_after_write)return {CallStatus::failed,true,5};
        } else {
            ++restore_writes;
            if(fault==Fault::restore_fails)return {CallStatus::failed,true,5};
            state=value;
        }
        return ok;
    }
};
template<class T> void exact_roundtrip(T original,T requested) {
    Fake<T> p(original);auto receipt=run_trial<T>(p);
    CHECK(receipt.passed());CHECK(receipt.proposed && *receipt.proposed==requested);
    CHECK(receipt.restoration_confirmed());CHECK(receipt.safe_to_inspect_next());
    CHECK(p.state==original);CHECK(p.writes==1 && p.restore_writes==1 && p.reads==3 && p.restore_reads==1);
    CHECK((p.order==std::array<unsigned,5>{1,2,3,4,5}));
}
template<class T> void no_write(T original,Outcome reason) {
    Fake<T> p(original);auto r=run_trial<T>(p);CHECK(r.outcome==reason);CHECK(!r.passed());
    CHECK(p.writes==0 && p.restore_writes==0 && p.reads==1);CHECK(r.safe_to_inspect_next());CHECK(p.state==original);
}
template<class T> void faults(T original) {
    for(auto f:{Fault::no_original,Fault::denied,Fault::cancel_before_write}) {
        Fake<T> p(original,f);auto r=run_trial<T>(p);CHECK(!r.passed());CHECK(!r.apply.attempted);
        CHECK(p.writes==0 && p.restore_writes==0);CHECK(r.safe_to_inspect_next());CHECK(p.state==original);
        CHECK(r.outcome==(f==Fault::cancel_before_write?Outcome::cancelled:Outcome::original_unavailable));
    }
    for(auto f:{Fault::cancel_after_write,Fault::apply_fails_after_write,Fault::applied_read_missing,Fault::applied_read_mismatch}) {
        Fake<T> p(original,f);auto r=run_trial<T>(p);CHECK(!r.passed());CHECK(r.apply.attempted);
        CHECK(r.restoration_confirmed() && r.safe_to_inspect_next());CHECK(p.restore_writes==1 && p.restore_reads==1);CHECK(p.state==original);
        CHECK(r.outcome==(f==Fault::cancel_after_write?Outcome::cancelled:f==Fault::apply_fails_after_write?Outcome::apply_failed:Outcome::applied_unconfirmed));
    }
    for(auto f:{Fault::restore_fails,Fault::restore_read_missing,Fault::restore_read_mismatch,Fault::identity_lost_after_write}) {
        Fake<T> p(original,f);auto r=run_trial<T>(p);CHECK(!r.passed());CHECK(r.apply.attempted);
        CHECK(!r.restoration_confirmed() && !r.safe_to_inspect_next());CHECK(r.outcome==Outcome::restore_unconfirmed);
        if(f==Fault::identity_lost_after_write)CHECK(p.restore_writes==0 && !r.restore.attempted);
        else CHECK(p.restore_writes==1 && p.restore_reads==1);
    }
}
}
int main() {
    exact_roundtrip(PowerState{1,0,0},PowerState{1,1,1}); // system default reset is distinct from explicit high QoS
    exact_roundtrip(PowerState{1,1,0},PowerState{1,1,1});
    exact_roundtrip(PowerState{1,4,0},PowerState{1,5,1}); // timer explicitly off preserved
    exact_roundtrip(PowerState{1,4,4},PowerState{1,5,5}); // timer explicitly on preserved
    exact_roundtrip(PowerState{1,5,4},PowerState{1,5,5});
    exact_roundtrip(MemoryState{5},MemoryState{4});
    for(auto x:{PowerState{0,0,0},PowerState{2,0,0},PowerState{1,2,0},PowerState{1,2,2},PowerState{1,3,0},PowerState{1,6,4},PowerState{1,7,5},PowerState{1,8,0},PowerState{1,0,1},PowerState{1,4,1},PowerState{1,5,2},PowerState{1,5,8}}) no_write(x,Outcome::original_unknown);
    for(auto x:{PowerState{1,1,1},PowerState{1,5,1},PowerState{1,5,5}})no_write(x,Outcome::original_ineligible);
    for(std::uint32_t p=1;p<5;++p)no_write(MemoryState{p},Outcome::original_ineligible);
    no_write(MemoryState{0},Outcome::original_unknown);no_write(MemoryState{6},Outcome::original_unknown);
    faults(PowerState{1,4,4});faults(MemoryState{5});
    std::printf("PASS: owned-child QoS portable contract checks=%u (no Windows APIs)\n",assertions);
}
