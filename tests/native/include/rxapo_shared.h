/* rxapo_shared.h - settings + meters shared between the rxvoice APO (inside
 * audiodg.exe) and controllers (rxapo-ctl, SonarGG, tablet agent).
 *
 * Transport, in order of preference:
 *   1. Named pagefile-backed section  "Global\rxvoice_apo_v1"
 *      (created by the APO; audiodg runs as LOCAL SERVICE in session 0, which
 *      holds SeCreateGlobalPrivilege. Controllers only OPEN it.)
 *   2. Fallback if (1) cannot be created: file-backed mapping
 *      %ProgramData%\rxvoice-apo\shm_v1.bin (same layout).
 * Overrides for tests (never set in production):
 *   RXAPO_SHM_NAME  - section name (e.g. "Local\rxapo_test")
 *   RXAPO_DATA_DIR  - directory for shm_v1.bin and settings.txt
 *
 * Security descriptor (SDDL) applied to the section / file:
 *   D:P(A;;GA;;;SY)(A;;GA;;;LS)(A;;GA;;;BA)(A;;GRGW;;;AU)S:(ML;;NW;;;LW)
 *   - SY, LS (LOCAL SERVICE = audiodg), BA: full access
 *   - AU (Authenticated Users): read + write (map read/write), no delete/WRITE_DAC
 *   - Mandatory label Low / No-Write-Up so medium- and low-integrity
 *     controllers can write (audiodg's objects would otherwise carry its
 *     integrity level).
 *   P = protected DACL (no inheritance).
 *
 * Concurrency: two seqlocks (settings, status). Even = stable, odd = being
 * written. Writers acquire by CAS even->odd, so several writers are safe.
 * The APO's real-time thread only ever TRIES (single CAS / single read
 * attempt) and retries on the next 10 ms call - it never spins or blocks.
 * Heartbeat = GetTickCount64() of the last APOProcess call (no syscall).
 */
#pragma once
#include <windows.h>
#include <stdint.h>
#include <string.h>
#include <atomic>
#include "rxvoice.h"

#define RXAPO_SHM_GLOBAL_NAME L"Global\\rxvoice_apo_v1"
#define RXAPO_SHM_FILE_NAME   L"shm_v1.bin"
#define RXAPO_SETTINGS_NAME   L"settings.txt"
#define RXAPO_SDDL            L"D:P(A;;GA;;;SY)(A;;GA;;;LS)(A;;GA;;;BA)(A;;GRGW;;;AU)S:(ML;;NW;;;LW)"

#define RXAPO_MAGIC   0x4F505852u /* 'RXPO' */
#define RXAPO_VERSION 1u
#define RXAPO_MAX_OVERRIDES 64

/* RxApoStatus.state bits */
#define RXAPO_STATE_LOCKED        0x1u /* LockForProcess done, streaming        */
#define RXAPO_STATE_RX_OK         0x2u /* rxvoice created + prepared            */
#define RXAPO_STATE_PASSTHROUGH   0x4u /* rxvoice failed -> dry passthrough     */
#define RXAPO_STATE_BYPASSED      0x8u /* disabled by settings (enabled = 0)    */

#pragma warning(push)
#pragma warning(disable : 4324) // padding from __declspec(align)
#pragma pack(push, 8)
typedef struct RxApoOverride {
    uint32_t id;
    float value;
} RxApoOverride;

typedef struct RxApoSettings {
    uint32_t enabled;        /* 1 process, 0 = rxvoice bypass (latency kept)  */
    uint32_t preset;         /* 0 leger, 1 normal, 2 fort                     */
    uint32_t override_count; /* <= RXAPO_MAX_OVERRIDES                        */
    uint32_t reserved;
    RxApoOverride overrides[RXAPO_MAX_OVERRIDES]; /* applied after preset     */
} RxApoSettings;

typedef struct RxApoStatus {
    uint32_t pid;              /* audiodg pid                                  */
    uint32_t state;            /* RXAPO_STATE_*                                */
    uint32_t sample_rate;
    uint32_t channels;
    uint32_t max_frames;
    uint32_t last_frames;      /* frames in the last APOProcess call           */
    uint32_t latency_samples;
    uint32_t reserved;
    uint64_t process_calls;
    uint64_t error_count;      /* rxv_process failures (dry fallback)          */
    float cpu_pct;             /* smoothed time in rxv_process / call period   */
    float cpu_peak_pct;        /* decaying peak                                */
    int64_t applied_settings_seq;
    RxvMeters meters;
} RxApoStatus;

typedef struct RxApoShared {
    uint32_t magic;            /* written last on init                          */
    uint32_t version;
    uint32_t size;             /* sizeof(RxApoShared)                           */
    uint32_t reserved0;
    uint8_t pad0[48];

    volatile LONG64 settings_seq;
    uint8_t pad1[56];
    RxApoSettings settings;

    __declspec(align(64)) volatile LONG64 status_seq;
    uint8_t pad2[56];
    RxApoStatus status;

    __declspec(align(64)) volatile LONG64 heartbeat_tick_ms; /* GetTickCount64 at last APOProcess */
    volatile LONG64 heartbeat_count;
    volatile LONG64 lock_tick_ms;      /* last LockForProcess                    */
    volatile LONG instances_alive;     /* APO objects constructed                */
    volatile LONG instances_locked;    /* APO objects between Lock/Unlock        */
} RxApoShared;
#pragma pack(pop)
#pragma warning(pop)

static_assert(sizeof(RxvMeters) == 16 * sizeof(float), "RxvMeters layout");

/* ------------------------------------------------------------------------- */
/* seqlock helpers                                                            */

/* Single non-blocking attempt. Returns false if another writer holds it. */
static inline bool rxapo_seq_try_begin(volatile LONG64* seq, LONG64* token)
{
    LONG64 s = *seq;
    if (s & 1) return false;
    if (InterlockedCompareExchange64(seq, s + 1, s) != s) return false;
    *token = s + 1;
    return true;
}

static inline void rxapo_seq_end(volatile LONG64* seq, LONG64 token)
{
    InterlockedExchange64(seq, token + 1); /* full barrier, makes it even */
}

/* Non-real-time writer: spins up to timeout_ms, then steals a lock left odd
 * by a writer that died mid-write. */
static inline LONG64 rxapo_seq_begin_blocking(volatile LONG64* seq, DWORD timeout_ms)
{
    ULONGLONG t0 = GetTickCount64();
    for (;;) {
        LONG64 tok;
        if (rxapo_seq_try_begin(seq, &tok)) return tok;
        if (GetTickCount64() - t0 > timeout_ms) {
            LONG64 s = *seq;
            if ((s & 1) && InterlockedCompareExchange64(seq, s + 2, s) == s) return s + 2;
        }
        YieldProcessor();
        Sleep(0);
    }
}

/* Single read attempt. Returns false if torn / being written. */
static inline bool rxapo_seq_try_read(const volatile LONG64* seq, const volatile void* src, void* dst,
                                      size_t n, LONG64* seen)
{
    LONG64 s1 = *seq;
    std::atomic_thread_fence(std::memory_order_acquire);
    if (s1 & 1) return false;
    memcpy(dst, (const void*)src, n);
    std::atomic_thread_fence(std::memory_order_acquire);
    LONG64 s2 = *seq;
    if (s1 != s2) return false;
    if (seen) *seen = s1;
    return true;
}

static inline bool rxapo_seq_read(const volatile LONG64* seq, const volatile void* src, void* dst, size_t n,
                                  LONG64* seen, int attempts = 1000)
{
    for (int i = 0; i < attempts; i++) {
        if (rxapo_seq_try_read(seq, src, dst, n, seen)) return true;
        YieldProcessor();
        if (i > 50) Sleep(0);
    }
    return false;
}

/* ------------------------------------------------------------------------- */
/* defaults / paths                                                           */

static inline void rxapo_default_settings(RxApoSettings* s)
{
    memset(s, 0, sizeof(*s));
    s->enabled = 1;
    s->preset = RXV_PRESET_NORMAL;
}

/* dir without trailing backslash */
static inline void rxapo_data_dir(wchar_t* out, size_t cch)
{
    DWORD n = GetEnvironmentVariableW(L"RXAPO_DATA_DIR", out, (DWORD)cch);
    if (n > 0 && n < cch) return;
    wchar_t pd[MAX_PATH];
    n = GetEnvironmentVariableW(L"ProgramData", pd, MAX_PATH);
    if (n == 0 || n >= MAX_PATH) wcscpy_s(pd, L"C:\\ProgramData");
    swprintf_s(out, cch, L"%s\\rxvoice-apo", pd);
}

static inline void rxapo_shm_name(wchar_t* out, size_t cch)
{
    DWORD n = GetEnvironmentVariableW(L"RXAPO_SHM_NAME", out, (DWORD)cch);
    if (n > 0 && n < cch) return;
    wcscpy_s(out, cch, RXAPO_SHM_GLOBAL_NAME);
}

/* ------------------------------------------------------------------------- */
/* settings file: "enabled 1" / "preset 1" / "param <id> <value>"            */

static inline bool rxapo_load_settings_file(RxApoSettings* s)
{
    wchar_t dir[MAX_PATH], path[MAX_PATH];
    rxapo_data_dir(dir, MAX_PATH);
    swprintf_s(path, L"%s\\%s", dir, RXAPO_SETTINGS_NAME);
    HANDLE f = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                           OPEN_EXISTING, 0, nullptr);
    if (f == INVALID_HANDLE_VALUE) return false;
    char buf[8192];
    DWORD got = 0;
    BOOL ok = ReadFile(f, buf, sizeof(buf) - 1, &got, nullptr);
    CloseHandle(f);
    if (!ok) return false;
    buf[got] = 0;
    RxApoSettings t;
    rxapo_default_settings(&t);
    char* ctx = nullptr;
    for (char* line = strtok_s(buf, "\r\n", &ctx); line; line = strtok_s(nullptr, "\r\n", &ctx)) {
        char key[32] = {0};
        unsigned a = 0;
        float v = 0;
        if (sscanf_s(line, "%31s", key, (unsigned)sizeof(key)) != 1 || key[0] == '#') continue;
        if (!strcmp(key, "enabled") && sscanf_s(line, "%*s %u", &a) == 1) t.enabled = a ? 1 : 0;
        else if (!strcmp(key, "preset") && sscanf_s(line, "%*s %u", &a) == 1 && a <= 2) t.preset = a;
        else if (!strcmp(key, "param") && sscanf_s(line, "%*s %u %f", &a, &v) == 2 &&
                 t.override_count < RXAPO_MAX_OVERRIDES && a < RXV_P_COUNT) {
            t.overrides[t.override_count].id = a;
            t.overrides[t.override_count].value = v;
            t.override_count++;
        }
    }
    *s = t;
    return true;
}

/* ------------------------------------------------------------------------- */
/* mapping                                                                    */

typedef struct RxApoMapping {
    HANDLE file;
    HANDLE map;
    RxApoShared* view;
    bool created;        /* we initialised the contents                       */
    bool file_backed;
    wchar_t where[MAX_PATH];
} RxApoMapping;

static inline void rxapo_init_contents(RxApoShared* sh)
{
    memset((void*)sh, 0, sizeof(*sh));
    sh->version = RXAPO_VERSION;
    sh->size = sizeof(RxApoShared);
    rxapo_default_settings(&sh->settings);
    rxapo_load_settings_file(&sh->settings);
    sh->settings_seq = 2; /* even, non-zero so a fresh APO applies it */
    std::atomic_thread_fence(std::memory_order_release);
    InterlockedExchange((volatile LONG*)&sh->magic, (LONG)RXAPO_MAGIC);
}

static inline bool rxapo_contents_valid(const RxApoShared* sh)
{
    return sh->magic == RXAPO_MAGIC && sh->version == RXAPO_VERSION && sh->size == sizeof(RxApoShared);
}

/* APO side: create (or open existing) section; fall back to file mapping. */
static inline bool rxapo_map_create(RxApoMapping* m)
{
    memset(m, 0, sizeof(*m));
    m->file = INVALID_HANDLE_VALUE;
    SECURITY_ATTRIBUTES sa = {sizeof(sa), nullptr, FALSE};
    PSECURITY_DESCRIPTOR sd = nullptr;
    typedef BOOL(WINAPI * PFN)(LPCWSTR, DWORD, PSECURITY_DESCRIPTOR*, PULONG);
    HMODULE adv = LoadLibraryW(L"advapi32.dll");
    PFN conv = adv ? (PFN)GetProcAddress(adv, "ConvertStringSecurityDescriptorToSecurityDescriptorW") : nullptr;
    if (conv && conv(RXAPO_SDDL, 1 /*SDDL_REVISION_1*/, &sd, nullptr)) sa.lpSecurityDescriptor = sd;

    wchar_t name[MAX_PATH];
    rxapo_shm_name(name, MAX_PATH);
    HANDLE h = CreateFileMappingW(INVALID_HANDLE_VALUE, &sa, PAGE_READWRITE, 0, sizeof(RxApoShared), name);
    if (!h && sd) { /* labelled SD refused? retry with DACL only */
        h = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, sizeof(RxApoShared), name);
    }
    bool existed = h && GetLastError() == ERROR_ALREADY_EXISTS;
    if (h) {
        wcscpy_s(m->where, name);
    } else {
        wchar_t dir[MAX_PATH], path[MAX_PATH];
        rxapo_data_dir(dir, MAX_PATH);
        CreateDirectoryW(dir, nullptr);
        swprintf_s(path, L"%s\\%s", dir, RXAPO_SHM_FILE_NAME);
        m->file = CreateFileW(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                              &sa, OPEN_ALWAYS, FILE_ATTRIBUTE_TEMPORARY | FILE_ATTRIBUTE_NOT_CONTENT_INDEXED, nullptr);
        if (m->file != INVALID_HANDLE_VALUE) {
            h = CreateFileMappingW(m->file, nullptr, PAGE_READWRITE, 0, sizeof(RxApoShared), nullptr);
            m->file_backed = true;
            existed = false; /* file contents validated below */
            wcscpy_s(m->where, path);
        }
    }
    if (sd) LocalFree(sd);
    if (adv) FreeLibrary(adv);
    if (!h) {
        if (m->file != INVALID_HANDLE_VALUE) CloseHandle(m->file);
        m->file = INVALID_HANDLE_VALUE;
        return false;
    }
    m->map = h;
    m->view = (RxApoShared*)MapViewOfFile(h, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, sizeof(RxApoShared));
    if (!m->view) {
        CloseHandle(h);
        if (m->file != INVALID_HANDLE_VALUE) CloseHandle(m->file);
        memset(m, 0, sizeof(*m));
        m->file = INVALID_HANDLE_VALUE;
        return false;
    }
    /* Callers serialise rxapo_map_create within a process (one mapping per
     * process), and only one audiodg exists, so there is no init race. */
    if ((!existed && !m->file_backed) || !rxapo_contents_valid(m->view)) {
        rxapo_init_contents(m->view);
        m->created = true;
    } else {
        /* a previous audiodg died mid-write: release stale seqlocks */
        LONG64 s = m->view->status_seq;
        if (s & 1) InterlockedCompareExchange64(&m->view->status_seq, s + 1, s);
    }
    return true;
}

/* Controller side: open only (never creates the named section). */
static inline bool rxapo_map_open(RxApoMapping* m)
{
    memset(m, 0, sizeof(*m));
    m->file = INVALID_HANDLE_VALUE;
    wchar_t name[MAX_PATH];
    rxapo_shm_name(name, MAX_PATH);
    HANDLE h = OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, FALSE, name);
    if (h) {
        wcscpy_s(m->where, name);
    } else {
        wchar_t dir[MAX_PATH], path[MAX_PATH];
        rxapo_data_dir(dir, MAX_PATH);
        swprintf_s(path, L"%s\\%s", dir, RXAPO_SHM_FILE_NAME);
        m->file = CreateFileW(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                              nullptr, OPEN_EXISTING, 0, nullptr);
        if (m->file == INVALID_HANDLE_VALUE) return false;
        LARGE_INTEGER sz;
        if (!GetFileSizeEx(m->file, &sz) || sz.QuadPart < (LONGLONG)sizeof(RxApoShared)) {
            CloseHandle(m->file);
            m->file = INVALID_HANDLE_VALUE;
            return false;
        }
        h = CreateFileMappingW(m->file, nullptr, PAGE_READWRITE, 0, sizeof(RxApoShared), nullptr);
        m->file_backed = true;
        wcscpy_s(m->where, path);
    }
    if (!h) {
        if (m->file != INVALID_HANDLE_VALUE) CloseHandle(m->file);
        m->file = INVALID_HANDLE_VALUE;
        return false;
    }
    m->map = h;
    m->view = (RxApoShared*)MapViewOfFile(h, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, sizeof(RxApoShared));
    if (!m->view || !rxapo_contents_valid(m->view)) {
        if (m->view) UnmapViewOfFile(m->view);
        CloseHandle(h);
        if (m->file != INVALID_HANDLE_VALUE) CloseHandle(m->file);
        memset(m, 0, sizeof(*m));
        m->file = INVALID_HANDLE_VALUE;
        return false;
    }
    return true;
}

static inline void rxapo_map_close(RxApoMapping* m)
{
    if (m->view) UnmapViewOfFile(m->view);
    if (m->map) CloseHandle(m->map);
    if (m->file != INVALID_HANDLE_VALUE && m->file) CloseHandle(m->file);
    memset(m, 0, sizeof(*m));
    m->file = INVALID_HANDLE_VALUE;
}
