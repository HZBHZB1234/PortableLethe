/* Offline fixture for test_launch_ready.py. The real winhttp.dll wraps the
 * executable's plain init export. No Unity, game files or .NET are needed. */
#include <stdio.h>
#include <wchar.h>
#include <windows.h>

typedef int (*init_fn)(const char *);
static init_fn init;
static int result, nested, plain, page_command;

/* The parent reads the event while this thread is stopped at each boundary. */
static void checkpoint(const char *stage) {
    puts(stage);
    fflush(stdout);
    if (getchar() == EOF)
        ExitProcess(10);
}

/* Exercise the actual window procedure without displaying a window on the
 * user's desktop. Only enumerate windows created by this test thread. */
static BOOL CALLBACK answer_page(HWND window, LPARAM timer) {
    wchar_t cls[64];
    if (!IsWindowVisible(window) || !GetClassNameW(window, cls, 64) ||
        lstrcmpW(cls, L"PortableLethePageClass"))
        return TRUE;
    KillTimer(NULL, (UINT_PTR)timer);
    checkpoint("page");
    if (!PostMessageW(window, page_command ? WM_COMMAND : WM_CLOSE, page_command, 0))
        ExitProcess(12);
    return FALSE;
}

static void CALLBACK page_timer(HWND window, UINT message, UINT_PTR id, DWORD time) {
    EnumThreadWindows(GetCurrentThreadId(), answer_page, (LPARAM)id);
}

static void setup_page(const char *mode) {
    wchar_t name[64];
    swprintf(name, 64, L"PortableLetheTest%lu", GetCurrentProcessId());
    HDESK desktop = CreateDesktopW(name, NULL, NULL, 0, GENERIC_ALL, NULL);
    if (!desktop || !SetThreadDesktop(desktop))
        ExitProcess(13);

    /* WM_COMMAND IDs from limbus_page.c. Close uses WM_CLOSE. */
    if (!lstrcmpA(mode, "vanilla")) page_command = 1001;
    else if (!lstrcmpA(mode, "private")) page_command = 1002;
    else if (!lstrcmpA(mode, "official")) page_command = 1004;
    else if (lstrcmpA(mode, "close")) ExitProcess(14);
    if (!SetTimer(NULL, 0, 80, page_timer))
        ExitProcess(15);
}

__declspec(dllexport) int il2cpp_init(const char *name) {
    if (nested)
        return 1;
    nested = 1;
    if (!plain && init("inner") != 1)
        ExitProcess(11);
    /* A forced mode must not be handed to the shim until outer init succeeds. */
    if (GetEnvironmentVariableA("PORTABLELETH_LAUNCH_MODE", NULL, 0))
        ExitProcess(16);
    checkpoint("initializing");
    return result;
}

static void startup(void) {
    char mode[32];
    DWORD n = GetEnvironmentVariableA("PORTABLELETH_LAUNCH_MODE", mode, sizeof(mode));
    if (!n || n >= sizeof(mode))
        ExitProcess(17);
    checkpoint(mode);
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
    if (argc != 2 && argc != 4)
        return 3;
    if (argc == 4) {
        plain = !lstrcmpA(argv[2], "plain");
        setup_page(argv[3]);
    }
    checkpoint("before");
    if (!LoadLibraryW(L".\\winhttp.dll"))
        return 1;
    checkpoint("pending");
    if (!lstrcmpA(argv[1], "early_exit") || !lstrcmpA(argv[1], "disabled"))
        return 0;
    result = !lstrcmpA(argv[1], "success");
    init = (init_fn)GetProcAddress(GetModuleHandleW(NULL), "il2cpp_init");
    if (!init || init == il2cpp_init || init("outer") != result)
        return 2;
    checkpoint("returned");
    /* A later successful init must neither bootstrap again nor turn a failed
     * outer init into a ready process. */
    if (init("repeat") != 1)
        return 4;
    checkpoint("repeated");
    return 0;
}
