#pragma once
#include "fixture_contract.hpp"

namespace opti::warp_fixture {
// An own-child producer receipt only. Deliberately separate from ETW normalization
// and from game/frame/display metrics; exact parent brackets and same QPC domain required.
struct OwnSubmissionCadence { unsigned count{}, intervals{}, low_us{}, mean_us{}, high_us{}; };
inline bool summarize_own_submissions(const ProducerReceipt& r,std::uint64_t frequency,
    std::int64_t first_tick,std::int64_t last_tick,OwnSubmissionCadence& out) noexcept {
    out={};
    if(r.calls!=present_count||!frequency||frequency>maximum_qpc_frequency||r.qpc_frequency!=frequency||
       first_tick<=0||last_tick<first_tick||static_cast<std::uint64_t>(last_tick-first_tick)>15*frequency)return false;
    std::uint64_t min=0,max=0,sum=0;std::int64_t last_before=0,last_after=0;
    for(std::size_t i=0;i<present_count;++i) {
        const auto& call=r.attempts[i];
        if(call.result!=0||call.before_qpc<first_tick||call.after_qpc<call.before_qpc||call.after_qpc>last_tick||
           static_cast<std::uint64_t>(call.after_qpc-call.before_qpc)>5*frequency||(i&&call.before_qpc<=last_after))return false;
        if(i) {
            const std::uint64_t delta=static_cast<std::uint64_t>(call.before_qpc-last_before);
            if(!delta||delta>5*frequency)return false;
            const auto us=delta*1000000u/frequency;
            if(!us||us>5000000u)return false;
            if(i==1||us<min)min=us;
            if(us>max)max=us;
            sum+=us;
        }
        last_before=call.before_qpc;last_after=call.after_qpc;
    }
    out={static_cast<unsigned>(present_count),static_cast<unsigned>(present_count-1),static_cast<unsigned>(min),
        static_cast<unsigned>(sum/(present_count-1)),static_cast<unsigned>(max)};
    return true;
}
} // namespace opti::warp_fixture
