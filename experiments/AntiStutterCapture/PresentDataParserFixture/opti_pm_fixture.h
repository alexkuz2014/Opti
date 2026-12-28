#pragma once
#include <stdint.h>

/* Internal x64 fixture ABI. Not a public IPC or product library. A caller must own
   the live memory containing the synchronous EVENT_RECORD. No data/path/ID leaves
   the aggregate, no provider or process is discovered/stopped. ABI v1. */
#if defined(_WIN32) && defined(OPTI_PM_BUILD_DLL)
#define OPM_API __declspec(dllexport)
#elif defined(_WIN32)
#define OPM_API __declspec(dllimport)
#else
#define OPM_API
#endif
#if defined(__cplusplus)
extern "C" {
#endif
struct _EVENT_RECORD;
typedef struct OpmFixture OpmFixture;
enum OpmSourceKind { OPM_SYNTHETIC_NO_ETW = 1, OPM_OWNED_WARP_RECEIPT = 2 };
enum OpmStatus { OPM_OK = 0, OPM_MATCHED_UNQUALIFIED = 1, OPM_GATE_CLOSED = 2,
    OPM_INVALID = 3, OPM_SCHEMA_UNAVAILABLE = 4, OPM_SCHEMA_REJECTED = 5,
    OPM_TARGET_REJECTED = 6, OPM_EVENT_REJECTED = 7, OPM_BOUND = 8,
    OPM_PARSER_MISMATCH = 9, OPM_TERMINAL_UNKNOWN = 10, OPM_UNAVAILABLE = 11 };
#define OPM_ABI_VERSION 1u
#define OPM_UNKNOWN_U32 UINT32_MAX
#define OPM_RECEIPT_SYNTHETIC_FINISHED 1u
/* Future independent actual owner must report all facts. Actual owned ingress is
   literally closed in this fixture; avoid interpreting these flags as authority. */
#define OPM_RECEIPT_OWNED_LEASE          (1u << 1)
#define OPM_RECEIPT_EXACT_PROVIDER_SCOPE (1u << 2)
#define OPM_RECEIPT_FINAL_QUERY          (1u << 3)
#define OPM_RECEIPT_STOP_CONFIRMED       (1u << 4)
#define OPM_RECEIPT_CLOSE_CONFIRMED      (1u << 5)
#define OPM_RECEIPT_CONSUMER_RETURNED    (1u << 6)
#define OPM_RECEIPT_DRAIN_CONFIRMED      (1u << 7)
#define OPM_RECEIPT_TARGET_ALIVE         (1u << 8)
#define OPM_RECEIPT_FINAL_LOSS_KNOWN     (1u << 9)
#define OPM_RECEIPT_COUNTERS_INDEPENDENT (1u << 10)
#define OPM_RECEIPT_REQUIRED_OWNED       0x7feu

typedef struct OpmConfig {
    uint32_t size, abi, source_kind, target_pid;
    uint64_t owner_token_hi, owner_token_lo;
    uint64_t borrowed_target_handle; /* actual caller-held x64 HANDLE; never use PID to open it */
    uint64_t target_creation_filetime, qpc_frequency, qpc_first, qpc_measure_start, qpc_last;
} OpmConfig;
typedef struct OpmTerminal {
    uint32_t size, abi, source_kind, target_pid;
    uint64_t owner_token_hi, owner_token_lo, target_creation_filetime, qpc_frequency;
    uint64_t qpc_first, qpc_measure_start, qpc_last;
    uint32_t receipt_flags, expected_start_count, expected_stop_count, expected_measure_pairs;
    uint32_t query_status, stop_status, close_status, consumer_status;
    uint32_t provider_events_lost, log_buffers_lost, realtime_buffers_lost, callback_drops, normalization_drops;
    uint32_t reserved;
} OpmTerminal;
typedef struct OpmSummary {
    uint32_t size, abi, status, source_kind;
    uint32_t matched_measure_pairs, matched_warmup_pairs, intentional_startup_omissions, parser_overflows;
    /* Both are always zero. This compares only submission event pairs in a fixture. */
    uint32_t native_capture_authenticated, displayed_fps_evidence, rendered_fps_evidence, can_authorize_action;
} OpmSummary;

OPM_API uint32_t opti_pm_fixture_begin(const OpmConfig* config, OpmFixture** out);
OPM_API uint32_t opti_pm_fixture_ingest(OpmFixture* fixture, const struct _EVENT_RECORD* record);
OPM_API uint32_t opti_pm_fixture_finish(OpmFixture* fixture, const OpmTerminal* terminal, OpmSummary* out);
OPM_API void opti_pm_fixture_destroy(OpmFixture* fixture);
/* One serialized caller per context, all pointers are internal borrowed data, not
   hostile IPC. No calls after finish except destroy; never concurrent destroy. */
#if defined(__cplusplus)
}
#endif
