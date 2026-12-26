// Dedicated x64 entry point for the mapping worker and its generator child.
// BepInEx ships a flat CoreCLR directory without the dotnet muxer or hostfxr.
#include <windows.h>
#include <stdio.h>
#include <stdlib.h>
#include <wchar.h>
#include <strsafe.h>

typedef int (WINAPI *init_fn)(const char *, const char *, int, const char **,
                              const char **, void **, unsigned *);
typedef int (WINAPI *run_fn)(void *, unsigned, int, const char **, const char *, unsigned *);
typedef int (WINAPI *stop_fn)(void *, unsigned, int *);

// Process-lifetime strings. CoreCLR's hosting ABI expects UTF-8, including argv.
static const char *utf8(const wchar_t *s) {
    int n = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, s, -1, NULL, 0, NULL, NULL);
    char *p = n ? malloc((size_t)n) : NULL;
    if (!p || !WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, s, -1, p, n, NULL, NULL)) {
        fputs("Mapping host: invalid path or argument\n", stderr);
        exit(2);
    }
    return p;
}

#define CAP 32768
int wmain(int argc, wchar_t **argv) {
    static wchar_t exe[CAP], home[CAP], rel[CAP], runtime[CAP], dll[CAP], worker[CAP], paths[2*CAP];
    DWORD len = GetModuleFileNameW(NULL, exe, CAP);
    if (!len || len >= CAP || wcschr(exe, L';') || !wcsrchr(exe, L'\\')) {
        fputs("Mapping host: invalid path (semicolons are not supported)\n", stderr);
        return 2;
    }
    wcscpy(home, exe);
    wcsrchr(home, L'\\')[1] = 0;
    if (FAILED(StringCchPrintfW(rel, CAP, L"%ls..\\..\\dotnet\\", home))) return 2;
    len = GetFullPathNameW(rel, CAP, runtime, NULL);
    if (!len || len >= CAP ||
        FAILED(StringCchPrintfW(dll, CAP, L"%lscoreclr.dll", runtime)) ||
        FAILED(StringCchPrintfW(worker, CAP, L"%lsPortableLethe.Mapping.Worker.dll", home)) ||
        FAILED(StringCchPrintfW(paths, 2*CAP, L"%ls;%ls", runtime, home))) return 2;

    HMODULE clr = LoadLibraryExW(dll, NULL, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!clr) {
        fprintf(stderr, "Mapping host: cannot load dotnet\\coreclr.dll (Win32 %lu)\n", GetLastError());
        return 3;
    }
    init_fn init = (init_fn)(void *)GetProcAddress(clr, "coreclr_initialize");
    run_fn run = (run_fn)(void *)GetProcAddress(clr, "coreclr_execute_assembly");
    stop_fn stop = (stop_fn)(void *)GetProcAddress(clr, "coreclr_shutdown_2");
    if (!init || !run || !stop) {
        fputs("Mapping host: incompatible CoreCLR exports\n", stderr);
        return 3;
    }
    const char *args[8];
    if (argc < 2 || argc - 1 > (int)ARRAYSIZE(args)) return 2;
    for (int i = 1; i < argc; ++i) args[i-1] = utf8(argv[i]);
    const char *keys[] = { "APP_PATHS", "APP_CONTEXT_BASE_DIRECTORY", "NATIVE_DLL_SEARCH_DIRECTORIES" };
    const char *values[] = { utf8(paths), utf8(home), utf8(paths) };
    void *host = NULL;
    unsigned domain = 0, code = 1;
    int hr = init(utf8(exe), "PortableLethe.Mapping", ARRAYSIZE(keys), keys, values, &host, &domain);
    if (hr < 0) {
        fprintf(stderr, "Mapping host: CoreCLR initialization failed (0x%08x)\n", (unsigned)hr);
        return 4;
    }
    hr = run(host, domain, argc - 1, args, utf8(worker), &code);
    int latched = 0;
    int shutdown = stop(host, domain, &latched);
    if (hr < 0 || shutdown < 0) {
        fprintf(stderr, "Mapping host: worker execution failed (0x%08x, 0x%08x)\n",
                (unsigned)hr, (unsigned)shutdown);
        return 5;
    }
    return (int)code;
}
