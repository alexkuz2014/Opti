#include "fixture_contract.hpp"
#include "own_submission_receipt.hpp"
#include "registration_receipt.hpp"
#include <algorithm>
#include <cmath>
#include <iostream>
#include <limits>
#include <stdexcept>

using namespace opti::warp_fixture;
namespace {
int checks{};
#define CHECK(expression) do { ++checks; if (!(expression)) throw std::runtime_error(#expression); } while (false)

// Observed Windows metadata scalar shape, but synthetic map identifier and event
// brackets. No assertion about an installed map name or actual event payload length.
ManifestReceipt manifest() {
    ManifestReceipt s{};
    s.provider=candidate_dxgi; s.descriptor=candidate_start;
    s.manifest_xml=true; s.regular_event_template=true; s.raw_template_flags=1;
    s.property_count=candidate_property_count; s.top_level_count=candidate_property_count;
    s.fields={{
        {Field::SwapChainOpaque,ScalarEncoding::Pointer64,OutputEncoding::HexNumeric,16,19,0,1,8,false,{}},
        {Field::Flags,ScalarEncoding::Unsigned32,OutputEncoding::UnsignedNumeric,8,8,0,1,4,true,{}},
        {Field::SyncInterval,ScalarEncoding::Unsigned32,OutputEncoding::UnsignedNumeric,8,8,0,1,4,false,{}},
        {Field::DirtyRects,ScalarEncoding::Unsigned32,OutputEncoding::UnsignedNumeric,8,8,0,1,4,false,{}},
        {Field::ScrollRects,ScalarEncoding::Unsigned32,OutputEncoding::UnsignedNumeric,8,8,0,1,4,false,{}}
    }};
    constexpr std::string_view synthetic="SyntheticFlagsMap";
    std::copy(synthetic.begin(),synthetic.end(),s.fields[1].map_name.begin());
    return s;
}
struct Example {
    ManifestReceipt schema=manifest();
    ProducerReceipt producer{};
    std::array<CandidateEvent,present_count> events{};
    std::size_t count=present_count;
    std::uint32_t pid=123;
    std::uint64_t frequency=1'000'000;
    LossReceipt loss=LossReceipt::ReportedZero;
    Example() {
        producer.calls=present_count;
        producer.qpc_frequency=frequency;
        std::int64_t tick=1'000'000;
        for (std::size_t i=0;i<events.size();++i) {
            if (i) tick += i % 2 ? 30'000 : 70'000;
            producer.attempts[i]={tick-20,tick+80,0};
            events[i]={candidate_dxgi,candidate_start,pid,tick,0x1234,present_flags,sync_interval};
        }
    }
    CadenceReceipt run() const {
        return normalize_candidate_fixture(schema,producer,events,count,pid,frequency,loss);
    }
};
void rejected(const Example& e, FixtureResult why) {
    auto result=e.run();
    CHECK(result.result==why);
    CHECK(result.calls==0 && result.intervals==0 && result.minimum_ms==0 && result.average_ms==0 && result.maximum_ms==0);
    CHECK(!result.native_capture());
}
void schema_cases() {
    static_assert(!native_fixture_approved);
    auto s=manifest();
    CHECK(candidate_shape(s));
    CHECK(exact_schema(s,manifest()));
    CHECK(named_field("pIDXGISwapChain")==Field::SwapChainOpaque);
    CHECK(named_field("Flags")==Field::Flags);
    CHECK(named_field("SyncInterval")==Field::SyncInterval);
    CHECK(named_field("DirtyRects")==Field::DirtyRects);
    CHECK(named_field("ScrollRects")==Field::ScrollRects);
    CHECK(named_field("flags")==Field::Unknown);
    CHECK(named_field("SwapChain")==Field::Unknown);
    s.provider.data1=0; CHECK(!candidate_shape(s));
    s=manifest(); ++s.descriptor.version; CHECK(!candidate_shape(s));
    s=manifest(); s.descriptor.keyword=0; CHECK(!candidate_shape(s));
    s=manifest(); s.manifest_xml=false; CHECK(!candidate_shape(s));
    s=manifest(); s.raw_template_flags=2; CHECK(!candidate_shape(s));
    s=manifest(); s.regular_event_template=false; CHECK(!candidate_shape(s));
    s=manifest(); s.property_count=4; CHECK(!candidate_shape(s));
    s=manifest(); s.top_level_count=2; CHECK(!candidate_shape(s));
    s=manifest(); s.fields[0]=s.fields[1]; CHECK(!candidate_shape(s));
    s=manifest(); s.fields[1].flags=1; CHECK(!candidate_shape(s));
    s=manifest(); s.fields[0].has_map=true; CHECK(!candidate_shape(s));
    s=manifest(); s.fields[1].count=2; CHECK(!candidate_shape(s));
    s=manifest(); s.fields[1].length=8; CHECK(!candidate_shape(s));
    s=manifest(); s.fields[0].encoding=ScalarEncoding::Unsigned32; CHECK(!candidate_shape(s));
    s=manifest(); s.fields[1].output=OutputEncoding::Unsupported; CHECK(!candidate_shape(s));
    s=manifest(); s.fields[0].raw_in_type=0; CHECK(!candidate_shape(s));
    s=manifest(); std::swap(s.fields[0],s.fields[1]); CHECK(!candidate_shape(s)); CHECK(!exact_schema(s,manifest()));
    s=manifest(); s.fields[0].length=0; CHECK(!candidate_shape(s)); CHECK(!exact_schema(s,manifest()));
    s=manifest(); s.fields[1].raw_out_type++; CHECK(!exact_schema(s,manifest()));
    s=manifest(); s.property_count=3; s.top_level_count=3; CHECK(!candidate_shape(s));
    s=manifest(); s.fields[1].map_name={}; CHECK(!candidate_shape(s));
    s=manifest(); s.fields[1].has_map=false; CHECK(!candidate_shape(s));
    s=manifest(); s.fields[1].map_name[0]='X'; CHECK(candidate_shape(s)); CHECK(!exact_schema(s,manifest()));
    s=manifest(); s.fields[1].map_name[0]='/'; CHECK(!candidate_shape(s));
    s=manifest(); s.fields[1].map_name.back()='x'; CHECK(!candidate_shape(s));
    s=manifest(); s.fields[1].map_name.fill('x'); CHECK(!candidate_shape(s));
    s=manifest(); s.fields[3].raw_in_type=7; CHECK(!candidate_shape(s));
    s=manifest(); s.fields[4].has_map=true; CHECK(!candidate_shape(s));
    s=manifest(); s.fields[4].map_name[0]='x'; CHECK(!candidate_shape(s));
}
void terminal_extent_cases() {
    // Synthetic complete documented record, not a reconstruction of actual provider data.
    std::array<unsigned char,81> buffer{};
    constexpr std::size_t complete=16;
    buffer[0]=0xAB; // documented record bytes are never examined by this trailing predicate
    auto r=inspect_terminal_extent(0,buffer.data(),complete,complete);
    CHECK(r.kind==TerminalExtent::Exact && r.tail_bytes==0 && r.tail_zero==1 && terminal_extent_accepted(r));
    r=inspect_terminal_extent(0,buffer.data(),complete+8,complete);
    CHECK(r.kind==TerminalExtent::ZeroTail && r.tail_bytes==8 && r.tail_zero==1 && terminal_extent_accepted(r));
    r=inspect_terminal_extent(0,buffer.data(),complete+64,complete);
    CHECK(r.kind==TerminalExtent::ZeroTail && r.tail_bytes==64 && r.tail_zero==1 && terminal_extent_accepted(r));
    r=inspect_terminal_extent(0,buffer.data(),complete+65,complete);
    CHECK(r.kind==TerminalExtent::OverBudget && r.tail_bytes==65 && r.tail_zero==2 && !terminal_extent_accepted(r));
    r=inspect_terminal_extent(16,buffer.data(),complete+8,complete);
    CHECK(r.kind==TerminalExtent::NonzeroNext && r.next==16 && r.tail_bytes==8 && r.tail_zero==2 && !terminal_extent_accepted(r));
    buffer[complete+7]=0x01;
    r=inspect_terminal_extent(0,buffer.data(),complete+8,complete);
    CHECK(r.kind==TerminalExtent::NonzeroTail && r.tail_bytes==8 && r.tail_zero==0 && !terminal_extent_accepted(r));
    r=inspect_terminal_extent(0,buffer.data(),complete-1,complete);
    CHECK(r.kind==TerminalExtent::Malformed && r.tail_zero==2 && !terminal_extent_accepted(r));
    r=inspect_terminal_extent(0,nullptr,complete+8,complete);
    CHECK(r.kind==TerminalExtent::Malformed && r.tail_zero==2 && !terminal_extent_accepted(r));
    r=inspect_terminal_extent(0,buffer.data(),65537,complete);
    CHECK(r.kind==TerminalExtent::Malformed && r.tail_zero==2 && !terminal_extent_accepted(r));
    r=inspect_terminal_extent(0,buffer.data(),complete,0);
    CHECK(r.kind==TerminalExtent::Malformed && r.tail_zero==2 && !terminal_extent_accepted(r));
    CHECK(!terminal_extent_accepted({}));
    CHECK(!terminal_extent_accepted({TerminalExtent::ZeroTail,0,65,1}));
}
void own_submission_receipt_cases() {
    Example e;
    const auto first=e.producer.attempts.front().before_qpc-1;
    const auto last=e.producer.attempts.back().after_qpc+1;
    OwnSubmissionCadence result{};
    CHECK(summarize_own_submissions(e.producer,e.frequency,first,last,result));
    CHECK(result.count==16 && result.intervals==15 && result.low_us==30000 && result.high_us==70000);
    CHECK(result.mean_us==(8*30000+7*70000)/15);
    // Parent interval belongs to the exact held child, not merely a plausible sequence.
    CHECK(!summarize_own_submissions(e.producer,e.frequency,first+2,last,result) && result.count==0);
    CHECK(!summarize_own_submissions(e.producer,e.frequency,first,last-2,result) && result.count==0);
    CHECK(!summarize_own_submissions(e.producer,e.frequency+1,first,last,result) && result.count==0);
    CHECK(!summarize_own_submissions(e.producer,e.frequency,first,first+16*e.frequency,result) && result.count==0);
    --e.producer.calls;
    CHECK(!summarize_own_submissions(e.producer,e.frequency,first,last,result) && result.count==0);
    e=Example{};e.producer.attempts.back().result=1;
    CHECK(!summarize_own_submissions(e.producer,e.frequency,first,last,result) && result.count==0);
    e=Example{};e.producer.attempts[1].before_qpc=e.producer.attempts[0].after_qpc;
    CHECK(!summarize_own_submissions(e.producer,e.frequency,first,last,result) && result.count==0);
}
void cadence_cases() {
    Example e;
    auto r=e.run();
    CHECK(r.result==FixtureResult::FixtureCadenceOnly && !r.native_capture());
    CHECK(r.calls==16 && r.intervals==15);
    CHECK(std::abs(r.minimum_ms-30)<1e-8 && std::abs(r.maximum_ms-70)<1e-8);
    CHECK(std::abs(r.average_ms-(8*30.0+7*70.0)/15)<1e-8);
    e=Example{}; e.schema.descriptor.id=43; rejected(e,FixtureResult::InvalidSchema);
    e=Example{}; --e.count; rejected(e,FixtureResult::CountMismatch);
    e=Example{}; ++e.count; rejected(e,FixtureResult::CountMismatch);
    e=Example{}; --e.producer.calls; rejected(e,FixtureResult::CountMismatch);
    e=Example{}; e.loss=LossReceipt::Unknown; rejected(e,FixtureResult::LossNotConfirmedZero);
    e=Example{}; e.loss=LossReceipt::ReportedNonzero; rejected(e,FixtureResult::LossNotConfirmedZero);
    e=Example{}; e.pid=0; rejected(e,FixtureResult::InvalidEvidence);
    e=Example{}; ++e.frequency; rejected(e,FixtureResult::InvalidEvidence);
    e=Example{}; e.frequency=e.producer.qpc_frequency=0; rejected(e,FixtureResult::InvalidEvidence);
    e=Example{}; e.frequency=e.producer.qpc_frequency=maximum_qpc_frequency+1; rejected(e,FixtureResult::InvalidEvidence);
    // Exact S_OK, no synthetic success from other successful HRESULT statuses or a failed attempt.
    e=Example{}; e.producer.attempts[3].result=1; rejected(e,FixtureResult::IncompleteCall);
    e=Example{}; e.producer.attempts[3].result=-1; rejected(e,FixtureResult::IncompleteCall);
    e=Example{}; e.producer.attempts[0].before_qpc=0; rejected(e,FixtureResult::IncompleteCall);
    e=Example{}; e.producer.attempts[0].after_qpc=0; rejected(e,FixtureResult::IncompleteCall);
    e=Example{}; e.producer.attempts[1].before_qpc=e.producer.attempts[0].after_qpc; rejected(e,FixtureResult::IncompleteCall);
    e=Example{}; ++e.events[2].pid; rejected(e,FixtureResult::UnexpectedEvent);
    e=Example{}; ++e.events[2].provider.data1; rejected(e,FixtureResult::UnexpectedEvent);
    e=Example{}; ++e.events[2].descriptor.version; rejected(e,FixtureResult::UnexpectedEvent);
    e=Example{}; e.events[2].flags|=1; rejected(e,FixtureResult::UnexpectedEvent);
    e=Example{}; ++e.events[2].sync; rejected(e,FixtureResult::UnexpectedEvent);
    e=Example{}; e.events[2].raw_qpc=e.producer.attempts[2].before_qpc-1; rejected(e,FixtureResult::UnexpectedEvent);
    e=Example{}; e.events[2].raw_qpc=e.producer.attempts[2].after_qpc+1; rejected(e,FixtureResult::UnexpectedEvent);
    e=Example{}; std::swap(e.events[2],e.events[3]); rejected(e,FixtureResult::UnexpectedEvent);
    e=Example{}; e.events[2].raw_qpc=e.events[1].raw_qpc; rejected(e,FixtureResult::UnexpectedEvent);
    e=Example{}; ++e.events[2].opaque_stream; rejected(e,FixtureResult::AmbiguousStream);
    e=Example{}; e.events[0].opaque_stream=0; rejected(e,FixtureResult::AmbiguousStream);
    // Contiguous positive QPC bounds are required; extreme raw values must not produce accepted timing.
    e=Example{}; e.events.back().raw_qpc=std::numeric_limits<std::int64_t>::max()-1;
    e.producer.attempts.back()={e.events.back().raw_qpc-1,e.events.back().raw_qpc+1,0};
    rejected(e,FixtureResult::InvalidEvidence);
}
}
int main() {
    try {
        schema_cases(); cadence_cases(); own_submission_receipt_cases(); terminal_extent_cases();
        std::cout << checks << " portable fixture assertions passed; no native capture, Windows or measured frames\n";
        return 0;
    } catch (const std::exception& e) {
        std::cerr << "portable assertion failed: " << e.what() << '\n';
        return 1;
    }
}
