// version.dll proxy loader for the Quadrillion Carrots multiplayer mod (QCMP).
// Forwards every version.dll export to the real system DLL, then loads
// <game dir>\QCMP\qcmp.dll on a background thread and hands it MinHook.
// Delete this file from the game folder to uninstall the mod.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>
#include <stdio.h>
#include "MinHook.h"

typedef uintptr_t (WINAPI *fwd8_t)(uintptr_t, uintptr_t, uintptr_t, uintptr_t,
                                   uintptr_t, uintptr_t, uintptr_t, uintptr_t);
static HMODULE g_real;
static HMODULE g_self;

static FARPROC real_proc(const char *name) {
    if (!g_real) {
        wchar_t path[MAX_PATH];
        GetSystemDirectoryW(path, MAX_PATH);
        lstrcatW(path, L"\\version.dll");
        g_real = LoadLibraryW(path);
    }
    return g_real ? GetProcAddress(g_real, name) : NULL;
}

// Every version.dll export takes at most 8 integer/pointer args and returns an
// integer/pointer, so a generic 8-slot forwarder is ABI-correct on x64.
#define FWD(name)                                                              \
    __declspec(dllexport) uintptr_t WINAPI qc_##name(                          \
        uintptr_t a, uintptr_t b, uintptr_t c, uintptr_t d, uintptr_t e,       \
        uintptr_t f, uintptr_t g, uintptr_t h) {                               \
        static fwd8_t p;                                                       \
        if (!p) p = (fwd8_t)real_proc(#name);                                  \
        return p ? p(a, b, c, d, e, f, g, h) : 0;                              \
    }

FWD(GetFileVersionInfoA)
FWD(GetFileVersionInfoByHandle)
FWD(GetFileVersionInfoExA)
FWD(GetFileVersionInfoExW)
FWD(GetFileVersionInfoSizeA)
FWD(GetFileVersionInfoSizeExA)
FWD(GetFileVersionInfoSizeExW)
FWD(GetFileVersionInfoSizeW)
FWD(GetFileVersionInfoW)
FWD(VerFindFileA)
FWD(VerFindFileW)
FWD(VerInstallFileA)
FWD(VerInstallFileW)
FWD(VerLanguageNameA)
FWD(VerLanguageNameW)
FWD(VerQueryValueA)
FWD(VerQueryValueW)

// ---- API handed to the managed mod ----
typedef struct QcHostApi {
    int version;
    int (*create_hook)(void *target, void *detour, void **original);
    int (*enable_hook)(void *target);
    int (*disable_hook)(void *target);
    int (*remove_hook)(void *target);
    // Version 2:
    // Runs pre(arg number self_arg) and then the original. The original may throw a C++ exception through this, which
    // it can't do through a hook written in C#.
    int (*hook_before)(void *target, void (*pre)(void *self), int self_arg);
    // Folders (or file name beginnings) nothing in this process may write to, as a double-null-terminated list.
    int (*guard_paths)(const wchar_t *prefixes);
    int (*guard_hits)(wchar_t *last, int chars);
} QcHostApi;

static int create_hook(void *t, void *d, void **o) { return (int)MH_CreateHook(t, d, o); }
static int enable_hook(void *t) { return (int)MH_EnableHook(t); }
static int disable_hook(void *t) { return (int)MH_DisableHook(t); }
static int remove_hook(void *t) { return (int)MH_RemoveHook(t); }

// ---- hook_before ----
typedef uintptr_t (*fn4_t)(uintptr_t, uintptr_t, uintptr_t, uintptr_t);
#define BEFORE_SLOTS 4
static struct { fn4_t orig; void (*pre)(void *); int self_arg; } g_before[BEFORE_SLOTS];
static int g_before_count;
static __declspec(noinline) void run_before(int i, uintptr_t a, uintptr_t b) {
    g_before[i].pre((void *)(g_before[i].self_arg ? b : a));
}
#define BEFORE(i) static uintptr_t before_##i(uintptr_t a, uintptr_t b, uintptr_t c, uintptr_t d) { \
    run_before(i, a, b); return g_before[i].orig(a, b, c, d); }
BEFORE(0) BEFORE(1) BEFORE(2) BEFORE(3)
static void *g_before_fn[BEFORE_SLOTS] = {before_0, before_1, before_2, before_3};

static int hook_before(void *target, void (*pre)(void *), int self_arg) {
    if (g_before_count >= BEFORE_SLOTS || self_arg < 0 || self_arg > 1) return -2;
    int i = g_before_count;
    g_before[i].pre = pre;
    g_before[i].self_arg = self_arg;
    int rc = (int)MH_CreateHook(target, g_before_fn[i], (void **)&g_before[i].orig);
    if (rc) return rc;
    g_before_count++;
    return (int)MH_EnableHook(target);
}

// ---- write guard ----
// The last line of defence for the player's real save: whatever path the game builds, and however it gets there,
// Windows calls that would write, move or delete something under a guarded path fail with "access denied".
#define GUARD_CHARS 4096
static wchar_t g_guard[2][GUARD_CHARS];
static const wchar_t *volatile g_guard_now; // swapped whole, so other threads never see half a list
static int g_guard_side;
static volatile LONG g_guard_hits;
static wchar_t g_guard_last[1024];

static int guarded(const wchar_t *path) {
    const wchar_t *list = g_guard_now;
    if (!path || !list || !*list) return 0;
    DWORD err = GetLastError();
    wchar_t full[2048];
    DWORD n = GetFullPathNameW(path, 2048, full, NULL); // also turns / into \\ and resolves ..
    int hit = 0;
    if (n > 0 && n < 2048) {
        const wchar_t *f = full;
        if (!wcsncmp(f, L"\\\\?\\", 4) || !wcsncmp(f, L"\\\\.\\", 4)) f += 4;
        for (const wchar_t *p = list; *p; p += lstrlenW(p) + 1)
            if (!_wcsnicmp(f, p, lstrlenW(p))) { hit = 1; break; }
        if (hit) {
            lstrcpynW(g_guard_last, f, 1024);
            InterlockedIncrement(&g_guard_hits);
        }
    }
    SetLastError(hit ? ERROR_ACCESS_DENIED : err);
    return hit;
}

#define WRITES (GENERIC_WRITE | GENERIC_ALL | MAXIMUM_ALLOWED | DELETE | FILE_WRITE_DATA | FILE_APPEND_DATA)
static HANDLE (WINAPI *o_CreateFileW)(LPCWSTR, DWORD, DWORD, LPSECURITY_ATTRIBUTES, DWORD, DWORD, HANDLE);
static HANDLE WINAPI h_CreateFileW(LPCWSTR p, DWORD acc, DWORD sh, LPSECURITY_ATTRIBUTES sa, DWORD disp, DWORD fl, HANDLE t) {
    if (((acc & WRITES) || disp != OPEN_EXISTING || (fl & FILE_FLAG_DELETE_ON_CLOSE)) && guarded(p)) return INVALID_HANDLE_VALUE;
    return o_CreateFileW(p, acc, sh, sa, disp, fl, t);
}
static HANDLE (WINAPI *o_CreateFile2)(LPCWSTR, DWORD, DWORD, DWORD, LPCREATEFILE2_EXTENDED_PARAMETERS);
static HANDLE WINAPI h_CreateFile2(LPCWSTR p, DWORD acc, DWORD sh, DWORD disp, LPCREATEFILE2_EXTENDED_PARAMETERS x) {
    if (((acc & WRITES) || disp != OPEN_EXISTING) && guarded(p)) return INVALID_HANDLE_VALUE;
    return o_CreateFile2(p, acc, sh, disp, x);
}
static BOOL (WINAPI *o_DeleteFileW)(LPCWSTR);
static BOOL WINAPI h_DeleteFileW(LPCWSTR p) { return guarded(p) ? FALSE : o_DeleteFileW(p); }
static BOOL (WINAPI *o_MoveFileExW)(LPCWSTR, LPCWSTR, DWORD);
static BOOL WINAPI h_MoveFileExW(LPCWSTR a, LPCWSTR b, DWORD f) {
    return guarded(a) || guarded(b) ? FALSE : o_MoveFileExW(a, b, f);
}
static BOOL (WINAPI *o_MoveFileWithProgressW)(LPCWSTR, LPCWSTR, LPPROGRESS_ROUTINE, LPVOID, DWORD);
static BOOL WINAPI h_MoveFileWithProgressW(LPCWSTR a, LPCWSTR b, LPPROGRESS_ROUTINE r, LPVOID d, DWORD f) {
    return guarded(a) || guarded(b) ? FALSE : o_MoveFileWithProgressW(a, b, r, d, f);
}
static BOOL (WINAPI *o_ReplaceFileW)(LPCWSTR, LPCWSTR, LPCWSTR, DWORD, LPVOID, LPVOID);
static BOOL WINAPI h_ReplaceFileW(LPCWSTR a, LPCWSTR b, LPCWSTR c, DWORD f, LPVOID x, LPVOID y) {
    return guarded(a) || guarded(b) || guarded(c) ? FALSE : o_ReplaceFileW(a, b, c, f, x, y);
}
static BOOL (WINAPI *o_CopyFileExW)(LPCWSTR, LPCWSTR, LPPROGRESS_ROUTINE, LPVOID, LPBOOL, DWORD);
static BOOL WINAPI h_CopyFileExW(LPCWSTR a, LPCWSTR b, LPPROGRESS_ROUTINE r, LPVOID d, LPBOOL c, DWORD f) {
    return guarded(b) ? FALSE : o_CopyFileExW(a, b, r, d, c, f);
}
static BOOL (WINAPI *o_CopyFileW)(LPCWSTR, LPCWSTR, BOOL);
static BOOL WINAPI h_CopyFileW(LPCWSTR a, LPCWSTR b, BOOL f) { return guarded(b) ? FALSE : o_CopyFileW(a, b, f); }

static int guard_hook(const char *name, void *detour, void **orig) {
    void *t = (void *)GetProcAddress(GetModuleHandleW(L"kernelbase.dll"), name);
    if (!t) return -1;
    int rc = (int)MH_CreateHook(t, detour, orig);
    return rc ? rc : (int)MH_EnableHook(t);
}

static int guard_paths(const wchar_t *prefixes) {
    static int installed;
    if (!installed) {
        int rc;
        if ((rc = guard_hook("CreateFileW", h_CreateFileW, (void **)&o_CreateFileW))) return rc;
        if ((rc = guard_hook("CreateFile2", h_CreateFile2, (void **)&o_CreateFile2))) return rc;
        if ((rc = guard_hook("DeleteFileW", h_DeleteFileW, (void **)&o_DeleteFileW))) return rc;
        if ((rc = guard_hook("MoveFileExW", h_MoveFileExW, (void **)&o_MoveFileExW))) return rc;
        if ((rc = guard_hook("MoveFileWithProgressW", h_MoveFileWithProgressW, (void **)&o_MoveFileWithProgressW))) return rc;
        if ((rc = guard_hook("ReplaceFileW", h_ReplaceFileW, (void **)&o_ReplaceFileW))) return rc;
        if ((rc = guard_hook("CopyFileExW", h_CopyFileExW, (void **)&o_CopyFileExW))) return rc;
        if ((rc = guard_hook("CopyFileW", h_CopyFileW, (void **)&o_CopyFileW))) return rc;
        installed = 1;
    }
    int n = 0;
    while (prefixes[n]) n += lstrlenW(prefixes + n) + 1;
    if (n + 1 > GUARD_CHARS) return -3;
    g_guard_side ^= 1;
    memcpy(g_guard[g_guard_side], prefixes, (n + 1) * sizeof(wchar_t));
    g_guard_now = g_guard[g_guard_side];
    return 0;
}

static int guard_hits(wchar_t *last, int chars) {
    if (last && chars > 0) lstrcpynW(last, g_guard_last, chars);
    return (int)g_guard_hits;
}

static QcHostApi g_api = {2, create_hook, enable_hook, disable_hook, remove_hook, hook_before, guard_paths, guard_hits};
// For harness/names/savecheck only: the same API without the game.
__declspec(dllexport) void qc_api_test(QcHostApi *out) { MH_Initialize(); *out = g_api; }

static void boot_log(const wchar_t *dir, const char *msg) {
    wchar_t p[MAX_PATH];
    wsprintfW(p, L"%s\\boot.log", dir);
    HANDLE h = CreateFileW(p, FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, NULL,
                           OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    if (h == INVALID_HANDLE_VALUE) return;
    char line[512];
    SYSTEMTIME st; GetLocalTime(&st);
    int n = wsprintfA(line, "[%02d:%02d:%02d pid %lu] %s\r\n", st.wHour, st.wMinute,
                      st.wSecond, GetCurrentProcessId(), msg);
    DWORD w; WriteFile(h, line, n, &w, NULL);
    CloseHandle(h);
}

static DWORD WINAPI boot_thread(LPVOID unused) {
    (void)unused;
    wchar_t dir[MAX_PATH], dll[MAX_PATH];
    GetModuleFileNameW(g_self, dir, MAX_PATH);
    wchar_t *slash = wcsrchr(dir, L'\\');
    if (slash) *slash = 0;
    lstrcatW(dir, L"\\QCMP");
    wsprintfW(dll, L"%s\\qcmp.dll", dir);

    char buf[64];
    if (GetEnvironmentVariableA("QCMP_DISABLE", buf, sizeof buf) > 0) {
        boot_log(dir, "QCMP_DISABLE set, not loading mod");
        return 0;
    }
    if (MH_Initialize() != MH_OK) { boot_log(dir, "MH_Initialize failed"); return 1; }

    HMODULE mod = LoadLibraryW(dll);
    if (!mod) {
        char m[128]; wsprintfA(m, "LoadLibrary(qcmp.dll) failed: %lu", GetLastError());
        boot_log(dir, m);
        return 1;
    }
    typedef int (*init_t)(QcHostApi *, const wchar_t *);
    init_t init = (init_t)GetProcAddress(mod, "qcmp_init");
    if (!init) { boot_log(dir, "qcmp_init export missing"); return 1; }
    boot_log(dir, "calling qcmp_init");
    int rc = init(&g_api, dir);
    char m[64]; wsprintfA(m, "qcmp_init returned %d", rc);
    boot_log(dir, m);
    return 0;
}

BOOL WINAPI DllMain(HINSTANCE inst, DWORD reason, LPVOID reserved) {
    (void)reserved;
    if (reason == DLL_PROCESS_ATTACH) {
        g_self = inst;
        DisableThreadLibraryCalls(inst);
        // Only the game itself gets the mod (UnityCrashHandler64.exe also loads version.dll from here).
        wchar_t exe[MAX_PATH];
        GetModuleFileNameW(NULL, exe, MAX_PATH);
        const wchar_t *base = wcsrchr(exe, L'\\');
        base = base ? base + 1 : exe;
        if (lstrcmpiW(base, L"Quadrillion_Carrots.exe") != 0) return TRUE;
        HANDLE t = CreateThread(NULL, 0, boot_thread, NULL, 0, NULL);
        if (t) CloseHandle(t);
    }
    return TRUE;
}
