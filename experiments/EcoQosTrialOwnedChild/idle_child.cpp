// Fixed inert engineering child only, never linked into Opti or distributed.
#ifndef OPTI_ECOQOS_OWNED_CHILD_TEST
#error Build only the separately authorized owned-child fixture.
#endif
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
int wmain(int argc, wchar_t**) noexcept
{
    static_assert(sizeof(void*) == 8);
    if (argc != 1) return 77; // no caller-supplied mode, PID, path or state
    Sleep(55000); // independent bound even if the disposable supervisor stops
    return 0;
}
