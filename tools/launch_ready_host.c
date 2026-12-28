/* Offline fixture for test_launch_ready.py. The real winhttp.dll wraps the
 * executable's plain init export. No Unity, game files or .NET are needed. */
#include <stdio.h>
#include <windows.h>

typedef int (*init_fn)(const char *);
static init_fn init;
static int result, nested;

/* The parent reads the event while this thread is stopped at each boundary. */
static void checkpoint(const char *stage) {
    puts(stage);
    fflush(stdout);
    if (getchar() == EOF)
        ExitProcess(10);
}

__declspec(dllexport) int il2cpp_init(const char *name) {
    if (nested)
        return 1;
    nested = 1;
    if (init("inner") != 1)
        ExitProcess(11);
    checkpoint("initializing");
    return result;
}

static void startup(void) {
    checkpoint("bootstrap");
}

__declspec(dllexport) int coreclr_initialize(const char *exe, const char *domain,
        int count, const char **keys, const char **values, void **host, unsigned *id) {
    *host = GetModuleHandleW(NULL);
    *id = 1;
    return 0;
}

__declspec(dllexport) int coreclr_create_delegate(void *host, unsigned id,
        const char *assembly, const char *type, const char *method, void **target) {
    *target = (void *)startup;
    return 0;
}

int main(int argc, char **argv) {
    checkpoint("before");
    if (argc != 2 || !LoadLibraryW(L".\\winhttp.dll"))
        return 1;
    checkpoint("pending");
    if (!lstrcmpA(argv[1], "cancel") || !lstrcmpA(argv[1], "disabled"))
        return 0;
    result = !lstrcmpA(argv[1], "success");
    init = (init_fn)GetProcAddress(GetModuleHandleW(NULL), "il2cpp_init");
    if (!init || init == il2cpp_init || init("outer") != result)
        return 2;
    checkpoint("returned");
    return 0;
}
