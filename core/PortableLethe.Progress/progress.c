// Read-only companion to StartupProgress. Never load Unity or signal the parent.
#include <windows.h>
#include <windowsx.h>
#include <shellapi.h>
#include <stdio.h>
#include <string.h>
#include "limbus_draw.h"
#include "limbus_theme.h"
#include "vendor/yyjson/yyjson.h"

#define T(zh,en) (chinese ? L##zh : L##en)
#define WIDTH 520
#define HEIGHT 272
#define EXTRA 176
#define ROWS 64
#define CHARS 810

static struct {
    const wchar_t *key, *zh, *en;
} stages[] = {
    { L"check", L"正在检查启动环境", L"Checking startup files" },
    { L"metadata", L"正在准备游戏元数据", L"Preparing game metadata" },
    { L"analyze", L"正在分析游戏程序集", L"Analyzing game assemblies" },
    { L"generate", L"正在生成互操作程序集", L"Generating interop assemblies" },
    { L"scan", L"正在扫描方法引用", L"Scanning method references" },
    { L"write", L"正在写入互操作程序集", L"Writing interop assemblies" },
    { L"verify", L"正在校验映射和成员绑定", L"Validating mappings and bindings" },
    { L"activate", L"正在启用映射", L"Activating mappings" },
    { L"handoff", L"正在启动 BepInEx", L"Starting BepInEx" }
};
static HWND window;
static LimbusCanvas *canvas;
static HANDLE parent, pipeIn;
static ULONGLONG started, stopped, copiedUntil;
static int chinese, expanded, failed, stage, pass, position = 2, count, offset, hot;
static wchar_t logs[ROWS][CHARS];
static const wchar_t *heading(void) {
    if (failed) return T("模组框架启动失败", "Mod framework startup failed");
    return chinese ? stages[stage].zh : stages[stage].en;
}

static void language(void) {
    chinese = PRIMARYLANGID(GetUserDefaultUILanguage()) == LANG_CHINESE;
    yyjson_doc *doc = yyjson_read_file("PortableLethe\\launcher.json", YYJSON_READ_ALLOW_BOM, NULL, NULL);
    if (!doc) return;
    const char *lang = yyjson_get_str(yyjson_obj_get(yyjson_doc_get_root(doc), "Language"));
    if (lang && !_strnicmp(lang, "zh", 2)) chinese = 1;
    if (lang && !_strnicmp(lang, "en", 2)) chinese = 0;
    yyjson_doc_free(doc);
}

static void update_title(void) {
    wchar_t title[160];
    swprintf(title, 160, L"PortableLethe  ·  %ls", heading());
    SetWindowTextW(window, title);
}

// A failure is terminal. Keep its diagnostics after the writer disconnects.
static int accept_line(const char *bytes, int n) {
    wchar_t line[4096];
    int size = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, bytes, n, line, 4095);
    if (!size) return 1;
    line[size] = 0;
    if (!wcscmp(line, L"D|done")) return 0;
    if (!wcscmp(line, L"E|failed")) {
        stopped = GetTickCount64();
        failed = 1;
        update_title();
        if (IsIconic(window)) FlashWindow(window, TRUE);
    } else if (!wcsncmp(line, L"L|", 2)) {
        lstrcpynW(logs[count++ % ROWS], line + 2, CHARS);
        if (offset > 0 && offset < ROWS - 8) offset++;
    } else if (!wcsncmp(line, L"S|", 2)) {
        wchar_t *value = wcschr(line + 2, L'|');
        if (!value) return 1;
        *value++ = 0;
        int next = _wtoi(value);
        if (next < 0 || next > 100) return 1;
        for (int i = 0; i < (int)ARRAYSIZE(stages); ++i) {
            if (wcscmp(line + 2, stages[i].key)) continue;
            if (!wcscmp(stages[i].key, L"analyze") && position >= 35) pass++;
            stage = i;
            position = next;
            update_title();
            break;
        }
    }
    return 1;
}

static int pump(void) {
    static char line[4096];
    static int used;
    if (WaitForSingleObject(parent, 0) != WAIT_TIMEOUT) return 0;
    for (int batch = 0; batch < 24 && !failed; ++batch) {
        char buf[4096];
        DWORD available, got;
        if (!PeekNamedPipe(pipeIn, NULL, 0, NULL, &available, NULL)) return 0;
        if (!available) break;
        if (!ReadFile(pipeIn, buf, min((DWORD)sizeof buf, available), &got, NULL) || !got) return 0;
        for (DWORD i = 0; i < got; ++i) {
            if (buf[i] == '\n') {
                if (!accept_line(line, used)) return 0;
                used = 0;
                if (failed) return 1;
            } else if (used < 4095) line[used++] = buf[i];
        }
    }
    return 1;
}

enum { DETAILS=1, COPY, OPEN, MINIMIZE, CLOSE };
static int hit(int x, int y) {
    if (y >= 10 && y < 46 && x >= 430 && x < 510) return x < 470 ? MINIMIZE : CLOSE;
    if (y < 216 || y >= 250) return 0;
    if (x >= 24 && x < 140) return DETAILS;
    if (failed && x >= 268 && x < 376) return COPY;
    if (x >= 384 && x < 496) return OPEN;
    return 0;
}

static void button(int id, const wchar_t *s, float x, float width) {
    draw_fill_rr(x, 216, width, 34, 8, id == COPY ?
        (hot == id ? LX_ACCENT_HOT : LX_ACCENT) : (hot == id ? LX_BORDER_CARD : LX_SURFACE_HOT));
    draw_text(LX_TXT_BUTTON, s, x, 216, width, 34, LX_TEXT);
}

static void paint(void) {
    if (!canvas || !draw_begin()) return;
    ULONGLONG now = GetTickCount64();
    unsigned seconds = (unsigned)(((stopped ? stopped : now) - started) / 1000);
    wchar_t elapsed[64];
    swprintf(elapsed, 64, T("已用 %02u:%02u", "Elapsed %02u:%02u"), seconds / 60, seconds % 60);
    draw_icon(24, 16, 32);
    draw_text(LX_TXT_WORDMARK, L"PortableLethe", 66, 12, 300, 40, LX_TEXT);
    if (hot == MINIMIZE || hot == CLOSE)
        draw_fill_rr(hot == MINIMIZE ? 430 : 470, 10, 40, 36, 8, hot == CLOSE ? LX_ACCENT : LX_SURFACE_HOT);
    draw_line(444, 28, 456, 28, 1.4f, LX_TEXT);
    draw_line(485, 23, 495, 33, 1.4f, LX_TEXT);
    draw_line(485, 33, 495, 23, 1.4f, LX_TEXT);
    draw_fill_rr(24, 66, 472, 134, 14, LX_SURFACE);
    draw_text(LX_TXT_HEADING, heading(), 42, 78, 325, 30, LX_TEXT);
    draw_text(LX_TXT_VERSION, elapsed, 368, 78, 110, 30, LX_TEXT_SUB);
    draw_fill_rr(42, 117, 436, 6, 3, LX_BORDER_CARD);
    float w = 4.36f * position;
    draw_fill_rr(42, 117, w, 6, 3, LX_ACCENT_HOT);
    if (!failed) {
        float x = (float)(now % 1800) / 1800 * (w + 58) - 58;
        draw_clip_push(42, 117, w, 6);
        draw_fill_rr(42 + x, 117, 58, 6, 3, LX_RGB(0xFFB6A3, .62f));
        draw_clip_pop();
    }
    const wchar_t *hint = failed ?
        T("本次启动可能无法加载模组。请查看详细信息或打开日志。", "Mods may not load this time. Check the details or open the logs.") :
        pass ? T("正在重新生成映射，请保持游戏运行。", "Rebuilding mappings in another pass. Please keep the game running.") :
        T("首次启动或游戏更新后可能需要几分钟，请勿重复启动。", "First launch or an update can take a few minutes. Please don't relaunch.");
    draw_text(LX_TXT_ROW, hint, 42, 136, 436, 24, LX_TEXT);
    draw_text(LX_TXT_FOOTER, failed && count ? logs[(count-1)%ROWS] :
        T("最小化或关闭此窗口不会中断启动。", "You can minimize this window. Setup will continue."),
        42, 161, 436, 22, LX_TEXT_SUB);
    button(DETAILS, expanded ? T("收起详情  ▴", "Less  ▴") : T("查看详情  ▾", "Details  ▾"), 24, 116);
    if (failed) button(COPY, copiedUntil > now ? T("已复制", "Copied") : T("复制诊断", "Copy details"), 268, 108);
    button(OPEN, T("打开日志目录", "Open log folder"), 384, 112);
    if (expanded) {
        draw_fill_rr(24, 266, 472, 162, 10, LX_BG_BOTTOM);
        int first = max(0, count - 8 - offset);
        for (int i = 0; i < 8 && first+i < count; ++i)
            draw_text(LX_TXT_FOOTER, logs[(first+i)%ROWS], 36, 271+19*i, 448, 19, LX_TEXT_SUB);
    }
    draw_stroke_rr(.5f,.5f,draw_width()-1,draw_height()-1,1,1,LX_BORDER_CARD);
    draw_end();
}

static void copy_details(void) {
    size_t cap = (ROWS+1)*(CHARS+2)*sizeof(wchar_t);
    HGLOBAL block = GlobalAlloc(GMEM_MOVEABLE, cap);
    if (!block) return;
    wchar_t *s = GlobalLock(block);
    if (s) {
        wcscpy(s, heading());
        for (int i = max(0, count-ROWS); i < count; i++) {
            wcscat(s, L"\r\n");
            wcscat(s, logs[i%ROWS]);
        }
        GlobalUnlock(block);
        if (OpenClipboard(window)) {
            if (EmptyClipboard() && SetClipboardData(CF_UNICODETEXT, block)) {
                block = NULL;
                copiedUntil = GetTickCount64() + 1800;
            }
            CloseClipboard();
        }
    }
    if (block) GlobalFree(block);
}

static void resize(UINT dpi, int center) {
    RECT area, r;
    GetWindowRect(window, &r);
    MONITORINFO mi = { .cbSize = sizeof(mi) };
    GetMonitorInfoW(MonitorFromWindow(window, MONITOR_DEFAULTTONEAREST), &mi);
    area = mi.rcWork;
    int w = MulDiv(WIDTH, dpi, 96);
    int h = MulDiv(HEIGHT + (expanded ? EXTRA : 0), dpi, 96);
    int x = center ? (area.left+area.right-w)/2 : r.left;
    int y = center ? (area.top+area.bottom-h)/2 : r.top;
    SetWindowPos(window, NULL, max(area.left,min(x,area.right-w)), max(area.top,min(y,area.bottom-h)),
                 w, h, SWP_NOACTIVATE | SWP_NOZORDER);
}

static LRESULT CALLBACK proc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    switch (msg) {
    case WM_DPICHANGED:
        if (window) {
            RECT *r = (RECT *)lp;
            SetWindowPos(hwnd, NULL, r->left, r->top, r->right-r->left, r->bottom-r->top, SWP_NOZORDER | SWP_NOACTIVATE);
        }
        return 0;
    case WM_SIZE:
        if (canvas && wp != SIZE_MINIMIZED) canvas_resize(canvas);
        return 0;
    case WM_ERASEBKGND: return 1;
    case WM_PAINT: {
        PAINTSTRUCT ps;
        BeginPaint(hwnd, &ps);
        paint();
        EndPaint(hwnd, &ps);
        return 0;
    }
    case WM_TIMER:
        if (!pump()) DestroyWindow(hwnd);
        else if (!IsIconic(hwnd)) InvalidateRect(hwnd, NULL, FALSE);
        return 0;
    case WM_MOUSEWHEEL:
        offset = max(0, min(min(count,ROWS)-8, offset - GET_WHEEL_DELTA_WPARAM(wp)/40));
        return 0;
    case WM_MOUSELEAVE: hot = 0; return 0;
    case WM_MOUSEMOVE:
    case WM_LBUTTONDOWN: {
        int x = MulDiv(GET_X_LPARAM(lp), 96, GetDpiForWindow(hwnd));
        int y = MulDiv(GET_Y_LPARAM(lp), 96, GetDpiForWindow(hwnd));
        hot = hit(x,y);
        if (msg == WM_MOUSEMOVE) {
            TRACKMOUSEEVENT track = { sizeof(track), TME_LEAVE, hwnd, 0 };
            TrackMouseEvent(&track);
            if (hot) SetCursor(LoadCursorW(NULL, IDC_HAND));
        } else if (hot == DETAILS) {
            expanded = !expanded;
            offset = 0;
            resize(GetDpiForWindow(hwnd), 0);
        } else if (hot == OPEN) {
            wchar_t dir[32768];
            DWORD len = GetFullPathNameW(L"PortableLethe\\logs", ARRAYSIZE(dir), dir, NULL);
            if (len && len < ARRAYSIZE(dir) && (GetFileAttributesW(dir) != INVALID_FILE_ATTRIBUTES))
                ShellExecuteW(hwnd, L"open", dir, NULL, NULL, SW_SHOWNORMAL);
        } else if (hot == COPY) copy_details();
        else if (hot == MINIMIZE) ShowWindow(hwnd, SW_MINIMIZE);
        else if (hot == CLOSE) PostMessageW(hwnd, WM_CLOSE, 0, 0);
        else if (y < 62) SendMessageW(hwnd, WM_NCLBUTTONDOWN, HTCAPTION, 0);
        return 0;
    }
    case WM_KEYDOWN:
        if (wp == VK_ESCAPE) PostMessageW(hwnd, WM_CLOSE, 0, 0);
        return 0;
    case WM_CLOSE:
        if (failed) DestroyWindow(hwnd);
        else ShowWindow(hwnd, SW_MINIMIZE);
        return 0;
    case WM_DESTROY: PostQuitMessage(0); return 0;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

int WINAPI wWinMain(HINSTANCE inst, HINSTANCE prev, PWSTR cmd, int show) {
    (void)prev; (void)cmd;
    int argc;
    wchar_t **args = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (!args || argc != 4 || wcsncmp(args[1], L"PortableLethe-", 14) ||
        wcslen(args[1]) != 46 || wcsspn(args[1]+14, L"0123456789abcdef") != 32) return 1;
    wchar_t path[96];
    swprintf(path, 96, L"\\\\.\\pipe\\%ls", args[1]);
    parent = OpenProcess(SYNCHRONIZE, FALSE, wcstoul(args[2], NULL, 10));
    started = GetTickCount64() - wcstoul(args[3], NULL, 10);
    LocalFree(args);
    if (!parent) return 2;
    pipeIn = CreateFileW(path, GENERIC_READ, 0, NULL, OPEN_EXISTING, SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, NULL);
    if (pipeIn == INVALID_HANDLE_VALUE) return 3;
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    language();
    WNDCLASSW wc = { .lpfnWndProc = proc, .hInstance = inst, .lpszClassName = L"PortableLetheProgress",
        .hCursor = LoadCursorW(NULL, IDC_ARROW),
        .hIcon = LoadImageW(NULL, L"icon.ico", IMAGE_ICON, 0, 0, LR_LOADFROMFILE | LR_DEFAULTSIZE) };
    if (!RegisterClassW(&wc)) return 4;
    window = CreateWindowExW(WS_EX_APPWINDOW, wc.lpszClassName, L"PortableLethe",
        WS_POPUP | WS_MINIMIZEBOX | WS_SYSMENU, 0, 0, WIDTH, HEIGHT, NULL, NULL, inst, NULL);
    if (!window) return 5;
    resize(GetDpiForWindow(window), 1);
    canvas = canvas_create(window, L"icon.ico");
    if (!canvas) return 6;
    canvas_use(canvas);
    update_title();
    if (!pump()) return 0;
    if (!SetTimer(window, 1, 60, NULL)) return 7;
    ShowWindow(window, show == SW_HIDE ? SW_HIDE : SW_SHOWNOACTIVATE);
    MSG msg;
    while (GetMessageW(&msg, NULL, 0, 0) > 0) {
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }
    canvas_destroy(canvas);
    CloseHandle(pipeIn);
    CloseHandle(parent);
    return 0;
}
