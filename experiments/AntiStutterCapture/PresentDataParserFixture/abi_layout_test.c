/* Portable ABI layout only; not a parser test. */
#include "opti_pm_fixture.h"
#include <stddef.h>
_Static_assert(sizeof(OpmConfig)==80,"config x64 ABI");
_Static_assert(sizeof(OpmTerminal)==128,"terminal ABI");
_Static_assert(sizeof(OpmSummary)==48,"summary ABI");
_Static_assert(offsetof(OpmConfig,target_creation_filetime)==40,"creation offset");
_Static_assert(offsetof(OpmTerminal,receipt_flags)==72,"terminal flags offset");
_Static_assert(offsetof(OpmSummary,native_capture_authenticated)==32,"no-claim offset");
_Static_assert(OPM_RECEIPT_REQUIRED_OWNED==0x7feu,"closed owned contract");
int main(void){return 0;}
