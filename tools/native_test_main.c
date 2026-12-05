/*
 * native_test_main.c — offline test host for the update pipeline's pure parts.
 *
 * Built as a separate executable from the SAME sources the DLL uses (limbus_hash.c,
 * limbus_zip.c, wincrt.c + vendored miniz), so an inflate or hash bug shows up without
 * launching the game. Not part of the shipped pack.
 *
 *   gcc -Os -nostdlib -Wl,-e,test_main tools\native_test_main.c \
 *       doorstop\src\windows\limbus_hash.c doorstop\src\windows\limbus_zip.c \
 *       doorstop\src\windows\wincrt.c doorstop\src\windows\vendor\miniz\miniz.c \
 *       -lkernel32 -o native_test.exe
 *
 * Paths come from the environment: LP_ZIP (archive to extract), LP_DEST (destination),
 * LP_OUT (result file). tools\native-test.ps1 drives all of it.
 */
#include "../doorstop/src/windows/limbus_hash.h"
#include "../doorstop/src/windows/limbus_zip.h"
#include "../doorstop/src/windows/wincrt.h"

#include <windows.h>

static HANDLE g_out;

static void out(const wchar_t *text) {
    char buf[1024];
    int n = WideCharToMultiByte(CP_UTF8, 0, text, -1, buf, sizeof(buf) - 1, NULL, NULL);
    if (n <= 1) return;
    DWORD written = 0;
    WriteFile(g_out, buf, (DWORD)(n - 1), &written, NULL);
}

static int failures;

static void check(const wchar_t *name, int ok, const wchar_t *detail) {
    wchar_t line[900];
    wsprintfW(line, TEXT("%s %s %s\r\n"), ok ? TEXT("PASS") : TEXT("FAIL"), name,
              detail ? detail : TEXT(""));
    out(line);
    if (!ok) failures++;
}

static void sha256_check(const char *data, int len, const wchar_t *expected, const wchar_t *name) {
    limb_sha256_ctx ctx;
    limb_sha256_init(&ctx);
    limb_sha256_update(&ctx, data, (unsigned int)len);
    unsigned char digest[32];
    limb_sha256_final(&ctx, digest);

    char hex[65];
    limb_sha256_hex(digest, hex);

    wchar_t got[80];
    MultiByteToWideChar(CP_UTF8, 0, hex, -1, got, 80);
    check(name, lstrcmpiW(got, expected) == 0, got);
}

static int g_entries;

static int count_entry(const wchar_t *name, int index, int count, void *user) {
    (void)name;
    (void)index;
    (void)user;
    g_entries = count;
    return 1;
}

static void env_path(const wchar_t *name, wchar_t *out_buf, int cap) {
    out_buf[0] = 0;
    GetEnvironmentVariableW(name, out_buf, cap);
}

void test_main(void) {
    init_crt();

    wchar_t out_path[MAX_PATH];
    env_path(L"LP_OUT", out_path, MAX_PATH);
    g_out = CreateFileW(out_path, GENERIC_WRITE, 0, NULL, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    if (g_out == INVALID_HANDLE_VALUE) ExitProcess(2);

    out(TEXT("== sha256 ==\r\n"));
    sha256_check("", 0,
                 TEXT("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"),
                 TEXT("sha256(\"\")"));
    sha256_check("abc", 3,
                 TEXT("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"),
                 TEXT("sha256(\"abc\")"));
    sha256_check("abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq", 56,
                 TEXT("248d6a61d20638b8e5c026930c3e6039a33ce45964ff2167f6ecedd419db06c1"),
                 TEXT("sha256(56 byte vector)"));

    /* 1,000,000 x 'a' in 4096-byte chunks (the one-million-a vector) */
    {
        char chunk[4096];
        for (int i = 0; i < 4096; i++) chunk[i] = 'a';
        limb_sha256_ctx ctx;
        limb_sha256_init(&ctx);
        for (int i = 0; i < 1000000 / 4096; i++) limb_sha256_update(&ctx, chunk, 4096);
        for (int i = 0; i < 1000000 % 4096; i++) limb_sha256_update(&ctx, "a", 1);
        unsigned char digest[32];
        limb_sha256_final(&ctx, digest);
        char hex[65];
        limb_sha256_hex(digest, hex);
        wchar_t got[80];
        MultiByteToWideChar(CP_UTF8, 0, hex, -1, got, 80);
        check(TEXT("sha256(1e6 x 'a')"),
              lstrcmpiW(got, TEXT("cdc76e5c9914fb9281a1c7e284d73e67f1809a48a497200e046d39ccc7112cd0")) == 0,
              got);
    }

    wchar_t zip[MAX_PATH], dest[MAX_PATH];
    env_path(L"LP_ZIP", zip, MAX_PATH);
    env_path(L"LP_DEST", dest, MAX_PATH);

    if (!zip[0] || !dest[0]) {
        check(TEXT("zip extract"), 0, TEXT("LP_ZIP/LP_DEST not set"));
    } else {
        out(TEXT("== zip ==\r\n"));
        char err[256];
        err[0] = 0;
        int r = limb_zip_extract(zip, dest, count_entry, NULL, err, 256);
        wchar_t werr[256];
        MultiByteToWideChar(CP_UTF8, 0, err, -1, werr, 256);
        check(TEXT("zip extract"), r == 1, werr);
        wchar_t detail[64];
        wsprintfW(detail, TEXT("%d entries"), g_entries);
        check(TEXT("zip entry count"), g_entries > 0, detail);
    }

    wchar_t summary[64];
    wsprintfW(summary, TEXT("failures=%d\r\n"), failures);
    out(summary);
    CloseHandle(g_out);
    ExitProcess(failures == 0 ? 0 : 1);
}
