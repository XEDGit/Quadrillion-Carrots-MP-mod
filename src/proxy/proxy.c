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
} QcHostApi;

static int create_hook(void *t, void *d, void **o) { return (int)MH_CreateHook(t, d, o); }
static int enable_hook(void *t) { return (int)MH_EnableHook(t); }
static int disable_hook(void *t) { return (int)MH_DisableHook(t); }
static int remove_hook(void *t) { return (int)MH_RemoveHook(t); }
static QcHostApi g_api = {1, create_hook, enable_hook, disable_hook, remove_hook};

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
