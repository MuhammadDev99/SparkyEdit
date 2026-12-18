// CrashLog.cpp: crash diagnostics: the vectored exception handler, the crash log and DRED. Split out of the former SceneRenderer.cpp; the code is unchanged.
#include "Internal/RendererContext.h"
#ifdef _WIN32
#include <tlhelp32.h>

// ---------------------------------------------------------------- crash diagnostics (SceneRenderer_crash.log in the working directory)
// A first chance access violation inside a native call of this DLL is written to the log with the module + offset of every frame (who crashed: SceneRenderer, the
// Diligent D3D12 engine, d3d12 / dxgi, or the GPU driver), the stage the frame was in, and the ray tracing state. A removed / hung GPU device is detected after
// every frame (and DRED is switched on, so the log also says WHICH GPU operation hung or faulted); the renderer then stops drawing instead of crashing.
// SPARKYEDIT_CRASHLOG=0 switches it all off, SPARKYEDIT_DRED=0 only DRED.
thread_local const char* volatile g_stage = "idle";
char                 g_ctxBuf[2048] = {}; // the last RtDiag, copied so the crash handler never touches a std::string
thread_local int     g_nativeDepth  = 0;
volatile LONG        g_crashLogs    = 0;
volatile bool        g_deviceLost   = false; // set when any renderer saw the GPU device removed: calls that create GPU objects then do nothing

static void GetSparkyLogDir(char* out, size_t cap)
{
    char localAppData[MAX_PATH] = {};
    DWORD n = GetEnvironmentVariableA("LOCALAPPDATA", localAppData, MAX_PATH);
    if (n > 0 && n < MAX_PATH - 32)
    {
        std::snprintf(out, cap, "%s\\SparkyEdit", localAppData);
        CreateDirectoryA(out, nullptr);
        std::snprintf(out, cap, "%s\\SparkyEdit\\Logs", localAppData);
        CreateDirectoryA(out, nullptr);
        return;
    }
    std::snprintf(out, cap, ".");
}

void CrashLogf(const char* fmt, ...)
{
    char    line[1400];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(line, sizeof(line), fmt, ap);
    va_end(ap);
    OutputDebugStringA(line);
    OutputDebugStringA("\n");
    char logDir[MAX_PATH];
    GetSparkyLogDir(logDir, sizeof(logDir));
    char logPath[MAX_PATH + 32];
    std::snprintf(logPath, sizeof(logPath), "%s\\SceneRenderer_crash.log", logDir);
    FILE* f = nullptr;
    if (fopen_s(&f, logPath, "a") == 0 && f)
    {
        std::fputs(line, f);
        std::fputc('\n', f);
        std::fclose(f);
    }
}

void DescribeAddress(DWORD64 a, char* out, size_t n)
{
    HMODULE h = nullptr;
    if (GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, reinterpret_cast<LPCSTR>(a), &h) && h)
    {
        char path[MAX_PATH] = {};
        GetModuleFileNameA(h, path, MAX_PATH);
        const char* base = std::strrchr(path, '\\');
        std::snprintf(out, n, "%s+0x%llX", base ? base + 1 : path, (unsigned long long)(a - (DWORD64)h));
    }
    else
        std::snprintf(out, n, "0x%llX (no module: JIT code or unknown)", (unsigned long long)a);
}

// ================================================================ deep diagnostics (see the comment in Internal/CrashLog.h)

namespace
{
struct CompileEvent
{
    volatile DWORD     Thread;
    char               Name[56];
    unsigned           SrcLen;
    unsigned           SrcHash;
    int                Dxc;
    volatile ULONGLONG Start;
    volatile ULONGLONG End; // 0 = still running
};
CompileEvent  g_compiles[32]       = {};
volatile LONG g_compileNext        = 0;
volatile LONG g_compilesInFlight   = 0;
volatile LONG g_heapOff            = 0;
char          g_lastCleanHeap[200] = "(no check yet)";
ULONGLONG     g_heapFrameMs        = 0;
} // namespace

int DiagCompileBegin(const char* name, const char* source, bool dxc)
{
    const LONG    inflight = InterlockedIncrement(&g_compilesInFlight);
    const LONG    slot     = (InterlockedIncrement(&g_compileNext) - 1) & 31;
    CompileEvent& e        = g_compiles[slot];
    e.End                  = 0;
    e.Thread               = GetCurrentThreadId();
    std::snprintf(e.Name, sizeof(e.Name), "%s", name ? name : "?");
    unsigned h = 2166136261u, len = 0;
    if (source)
        for (const unsigned char* c = reinterpret_cast<const unsigned char*>(source); *c; ++c, ++len)
            h = (h ^ *c) * 16777619u;
    e.SrcLen  = len;
    e.SrcHash = h;
    if (source && len && GetEnvInt("SPARKYEDIT_SHADERDUMP", 1) != 0)
    {
        static volatile LONG s_dumped = 0;
        char                 logDir[MAX_PATH];
        GetSparkyLogDir(logDir, sizeof(logDir));
        char shaderDir[MAX_PATH + 32];
        std::snprintf(shaderDir, sizeof(shaderDir), "%s\\SceneRenderer_shaders", logDir);
        char path[MAX_PATH + 64];
        std::snprintf(path, sizeof(path), "%s\\%08X.hlsl", shaderDir, h);
        if (GetFileAttributesA(path) == INVALID_FILE_ATTRIBUTES && InterlockedIncrement(&s_dumped) <= 60)
        {
            CreateDirectoryA(shaderDir, nullptr);
            FILE* f = nullptr;
            if (fopen_s(&f, path, "wb") == 0 && f)
            {
                std::fprintf(f, "// shader '%s' (%s), thread %lu\n", e.Name, dxc ? "DXC" : "FXC", (unsigned long)GetCurrentThreadId());
                std::fwrite(source, 1, len, f);
                std::fclose(f);
            }
        }
    }
    e.Dxc     = dxc ? 1 : 0;
    e.Start   = GetTickCount64();
    if (inflight > 1)
    {
        static volatile LONG s_notes = 0;
        if (InterlockedIncrement(&s_notes) <= 6)
            CrashLogf("==== NOTE: %ld shader compiles at the same time inside SceneRenderer.dll: thread %lu starts '%s' ====", (long)inflight, (unsigned long)GetCurrentThreadId(), e.Name);
    }
    return (int)slot;
}

void DiagCompileEnd(int slot)
{
    if (slot >= 0 && slot < 32)
        g_compiles[slot].End = GetTickCount64();
    InterlockedDecrement(&g_compilesInFlight);
}

static int HeapCheckLevel()
{
    static const int level = (int)GetEnvInt("SPARKYEDIT_HEAPCHECK", 1);
    return level;
}

bool DiagHeapFrameDue()
{
    if (HeapCheckLevel() < 2 || g_heapOff)
        return false;
    const ULONGLONG now = GetTickCount64();
    if (now - g_heapFrameMs < 1000)
        return false;
    g_heapFrameMs = now;
    return true;
}

namespace
{
void HexDump(const char* label, DWORD64 addr);
void LogOtherThreads();
} // namespace

// A heap that fails HeapValidate is checked AGAIN (a heap another thread was creating or destroying at that very moment, e.g. a private compiler heap, fails once and is fine a moment later;
// real damage stays). Only a failure that persists is reported as corruption, with the heap, the block HeapWalk stops at and the memory around it.
void DiagHeapCheck(const char* where, bool force)
{
    if ((HeapCheckLevel() < 1 && !force) || g_heapOff)
        return;
    LARGE_INTEGER t0, t1, fq;
    QueryPerformanceCounter(&t0);
    HANDLE heaps[256];
    DWORD  n = GetProcessHeaps(256, heaps);
    if (n > 256)
        n = 256;
    HANDLE badH[8];
    int    nb = 0;
    // Only the default process heap is validated (unless this is the forced check inside the crash handler). HeapValidate takes NO lock on a heap created with HEAP_NO_SERIALIZE,
    // and the private heaps of d3dcompiler / the driver compilers are of that kind and in use by their own (async compile) threads: validating them from this thread is a data race
    // (Application Verifier: "VERIFIER STOP 3: multithreaded access in HEAP_NO_SERIALIZE heap"; without the verifier it shows up as false "corruption" or an access violation inside ntdll).
    // The process heap is serialized, so checking it is safe; page heap (cdb + debug_crash.py) is the right tool for the other heaps.
    for (DWORD i = 0; i < n; ++i)
    {
        if (!force && heaps[i] != GetProcessHeap())
            continue;
        if (!HeapValidate(heaps[i], 0, nullptr) && nb < 8)
            badH[nb++] = heaps[i];
    }
    QueryPerformanceCounter(&t1);
    QueryPerformanceFrequency(&fq);
    const double ms = (double)(t1.QuadPart - t0.QuadPart) * 1000.0 / (double)fq.QuadPart;

    if (nb)
    {
        const int firstFail = nb;
        for (int attempt = 0; attempt < 3 && nb; ++attempt)
        {
            if (attempt)
                Sleep(2);
            HANDLE now[256];
            DWORD  m = GetProcessHeaps(256, now);
            if (m > 256)
                m = 256;
            int keep = 0;
            for (int i = 0; i < nb; ++i)
            {
                bool present = false;
                for (DWORD j = 0; j < m; ++j)
                    if (now[j] == badH[i])
                        present = true;
                if (present && !HeapValidate(badH[i], 0, nullptr))
                    badH[keep++] = badH[i];
            }
            nb = keep;
        }
        if (nb == 0)
        {
            static volatile LONG s_transient = 0;
            if (InterlockedIncrement(&s_transient) <= 3)
                CrashLogf("NOTE: %d heap(s) failed HeapValidate at '%s' (thread %lu, %lu heaps) but were gone or valid again on the re-check: another thread was creating / destroying a heap at that moment, NOT corruption",
                          firstFail, where ? where : "?", (unsigned long)GetCurrentThreadId(), (unsigned long)n);
        }
        else
        {
            static volatile LONG s_logs = 0;
            if (InterlockedIncrement(&s_logs) <= 4)
            {
                CrashLogf("==== HEAP CORRUPTION CONFIRMED (still invalid after re-checks): %d of %lu process heaps at '%s' (thread %lu). Last check that was still clean: '%s'. The damage happened between the two. ====", nb,
                          (unsigned long)n, where ? where : "?", (unsigned long)GetCurrentThreadId(), g_lastCleanHeap);
                for (int i = 0; i < nb; ++i)
                {
                    HANDLE h = badH[i];
                    CrashLogf("  bad heap 0x%llX%s", (unsigned long long)(uintptr_t)h, h == GetProcessHeap() ? " (the default process heap)" : "");
                    PROCESS_HEAP_ENTRY e = {};
                    e.lpData             = nullptr;
                    unsigned long   count = 0;
                    PVOID           lastData = nullptr;
                    DWORD           lastSize = 0;
                    WORD            lastFlags = 0;
                    if (HeapLock(h))
                    {
                        while (HeapWalk(h, &e))
                        {
                            ++count;
                            lastData  = e.lpData;
                            lastSize  = e.cbData;
                            lastFlags = e.wFlags;
                        }
                        const DWORD err = GetLastError();
                        HeapUnlock(h);
                        CrashLogf("  HeapWalk visited %lu entries and stopped with error %lu (259 = walked to the end, anything else = it hit the damaged block right after the last entry); last entry: data 0x%llX size %lu flags 0x%X",
                                  count, (unsigned long)err, (unsigned long long)(uintptr_t)lastData, (unsigned long)lastSize, (unsigned)lastFlags);
                        if (err != 259 && lastData)
                            HexDump("the end of the last good block", (DWORD64)(uintptr_t)lastData + lastSize);
                    }
                }
                LogOtherThreads();
            }
        }
    }
    else
        std::snprintf(g_lastCleanHeap, sizeof(g_lastCleanHeap), "%s", where ? where : "?");
    if (ms > 300.0)
    {
        g_heapOff = 1;
        CrashLogf("NOTE: one heap check took %.0f ms, the heap checks are switched off for this run (SPARKYEDIT_HEAPCHECK=0 does it for good)", ms);
    }
}

namespace
{
void HexDump(const char* label, DWORD64 addr)
{
    if (addr < 0x10000 || addr == 0xFFFFFFFFFFFFFFFFull)
        return;
    unsigned char buf[64];
    bool          ok = true;
    __try
    {
        std::memcpy(buf, reinterpret_cast<const void*>(addr), sizeof(buf));
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
        ok = false;
    }
    if (!ok)
        return;
    char hex[64 * 3 + 1];
    char asc[65];
    for (int i = 0; i < 64; ++i)
    {
        std::snprintf(hex + i * 3, 4, "%02X ", buf[i]);
        asc[i] = (buf[i] >= 32 && buf[i] < 127) ? (char)buf[i] : '.';
    }
    asc[64] = 0;
    CrashLogf("  memory behind %s = 0x%llX: %s|%s|", label, (unsigned long long)addr, hex, asc);
}

void StackScan(DWORD64 rsp)
{
    for (int i = 0; i < 64; ++i)
    {
        DWORD64 v   = 0;
        bool    bad = false;
        __try
        {
            v = *reinterpret_cast<const DWORD64*>(rsp + (DWORD64)i * 8);
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            bad = true;
        }
        if (bad)
            break;
        HMODULE h = nullptr;
        if (v > 0x10000 && GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, reinterpret_cast<LPCSTR>(v), &h) && h)
        {
            char where[300];
            DescribeAddress(v, where, sizeof(where));
            CrashLogf("  stack scan [rsp+0x%X] = %s", i * 8, where);
        }
    }
}

int UnwindRaw(CONTEXT ctx, DWORD64* out, int maxFrames)
{
    int n = 0;
    while (n < maxFrames && ctx.Rip)
    {
        out[n++]                = ctx.Rip;
        DWORD64           base = 0;
        PRUNTIME_FUNCTION fn   = RtlLookupFunctionEntry(ctx.Rip, &base, nullptr);
        if (!fn)
        {
            if (!ctx.Rsp)
                break;
            DWORD64 ret = 0;
            bool    bad = false;
            __try
            {
                ret = *reinterpret_cast<DWORD64*>(ctx.Rsp);
            }
            __except (EXCEPTION_EXECUTE_HANDLER)
            {
                bad = true;
            }
            if (bad)
                break;
            ctx.Rip = ret;
            ctx.Rsp += 8;
        }
        else
        {
            PVOID   handlerData = nullptr;
            DWORD64 frame       = 0;
            RtlVirtualUnwind(UNW_FLAG_NHANDLER, base, ctx.Rip, fn, &ctx, &handlerData, &frame, nullptr);
        }
    }
    return n;
}

struct ThreadSnap
{
    DWORD   Tid;
    int     N;
    DWORD64 Pc[16];
    char    Name[48];
};

// The stacks of every other thread at the moment of the crash: if one of them is inside d3dcompiler_47.dll while this thread crashed inside the same compiler,
// the crash is a concurrency problem, not a bad shader.
void LogOtherThreads()
{
    typedef HRESULT(WINAPI * PFN_GetThreadDescription)(HANDLE, PWSTR*);
    static ThreadSnap        snaps[96];
    HANDLE                   handles[96];
    bool                     suspended[96] = {};
    int                      count         = 0;
    const DWORD              me = GetCurrentThreadId(), pid = GetCurrentProcessId();
    PFN_GetThreadDescription getDesc = reinterpret_cast<PFN_GetThreadDescription>(GetProcAddress(GetModuleHandleA("kernel32.dll"), "GetThreadDescription"));

    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
    if (snap == INVALID_HANDLE_VALUE)
        return;
    THREADENTRY32 te = {};
    te.dwSize        = sizeof(te);
    if (Thread32First(snap, &te))
    {
        do
        {
            if (te.th32OwnerProcessID != pid || te.th32ThreadID == me || count >= 96)
                continue;
            HANDLE h = OpenThread(THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT | THREAD_QUERY_LIMITED_INFORMATION, FALSE, te.th32ThreadID);
            if (!h)
                continue;
            ThreadSnap& s = snaps[count];
            s.Tid         = te.th32ThreadID;
            s.N           = 0;
            s.Name[0]     = 0;
            if (getDesc)
            {
                PWSTR d = nullptr;
                if (SUCCEEDED(getDesc(h, &d)) && d)
                {
                    WideCharToMultiByte(CP_UTF8, 0, d, -1, s.Name, (int)sizeof(s.Name) - 1, nullptr, nullptr);
                    s.Name[sizeof(s.Name) - 1] = 0;
                    LocalFree(d);
                }
            }
            handles[count++] = h;
        } while (Thread32Next(snap, &te));
    }
    CloseHandle(snap);

    for (int i = 0; i < count; ++i)
        suspended[i] = SuspendThread(handles[i]) != (DWORD)-1;
    for (int i = 0; i < count; ++i)
    {
        if (!suspended[i])
            continue;
        CONTEXT cx      = {};
        cx.ContextFlags = CONTEXT_CONTROL | CONTEXT_INTEGER;
        if (GetThreadContext(handles[i], &cx))
            snaps[i].N = UnwindRaw(cx, snaps[i].Pc, 16);
    }
    for (int i = 0; i < count; ++i)
    {
        if (suspended[i])
            ResumeThread(handles[i]);
        CloseHandle(handles[i]);
    }

    CrashLogf("  ---- the other %d threads of the process at the crash (top frames; threads that are only waiting show ntdll / kernelbase) ----", count);
    for (int i = 0; i < count; ++i)
    {
        const ThreadSnap& s = snaps[i];
        if (s.N == 0)
            continue;
        CrashLogf("  thread %lu '%s':", (unsigned long)s.Tid, s.Name);
        bool inCompiler = false;
        for (int f = 0; f < s.N; ++f)
        {
            char where[300];
            DescribeAddress(s.Pc[f], where, sizeof(where));
            if (std::strstr(where, "d3dcompiler"))
                inCompiler = true;
            CrashLogf("    #%02d %s", f, where);
        }
        if (inCompiler)
            CrashLogf("  >>>> thread %lu is INSIDE d3dcompiler_47.dll at the same moment: concurrent shader compiles are the cause <<<<", (unsigned long)s.Tid);
    }
}

void LogModules()
{
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, GetCurrentProcessId());
    if (snap == INVALID_HANDLE_VALUE)
        return;
    MODULEENTRY32W me = {};
    me.dwSize         = sizeof(me);
    int n             = 0;
    if (Module32FirstW(snap, &me))
    {
        do
        {
            ++n;
            CrashLogf("  module %ls  base 0x%llX size 0x%lX  %ls", me.szModule, (unsigned long long)(uintptr_t)me.modBaseAddr, (unsigned long)me.modBaseSize, me.szExePath);
        } while (Module32NextW(snap, &me));
    }
    CloseHandle(snap);
    CrashLogf("  %d modules loaded (look for a d3dcompiler_47.dll in the app folder, overlays / hooks, a second GL / ANGLE stack)", n);
}

void LogCompileRing()
{
    const ULONGLONG now = GetTickCount64();
    const LONG      cur = g_compileNext;
    CrashLogf("  ---- the last shader compiles of SceneRenderer.dll (%ld in flight now) ----", (long)g_compilesInFlight);
    for (int k = 0; k < 12 && k < cur; ++k)
    {
        const CompileEvent& e = g_compiles[(cur - 1 - k) & 31];
        if (e.Start == 0)
            continue;
        if (e.End == 0)
            CrashLogf("  thread %lu '%s' (%s, source %u bytes, hash %08X): STILL COMPILING, started %llu ms ago", (unsigned long)e.Thread, e.Name, e.Dxc ? "DXC" : "FXC", e.SrcLen, e.SrcHash,
                      (unsigned long long)(now - e.Start));
        else
            CrashLogf("  thread %lu '%s' (%s, source %u bytes, hash %08X): took %llu ms, finished %llu ms ago", (unsigned long)e.Thread, e.Name, e.Dxc ? "DXC" : "FXC", e.SrcLen, e.SrcHash,
                      (unsigned long long)(e.End - e.Start), (unsigned long long)(now - e.End));
    }
}

void DeepDump(EXCEPTION_POINTERS* ep)
{
#if defined(_M_X64)
    static thread_local bool busy = false;
    if (busy)
        return;
    busy             = true;
    const CONTEXT& c = *ep->ContextRecord;

    ULONG_PTR lo = 0, hi = 0;
    GetCurrentThreadStackLimits(&lo, &hi);
    CrashLogf("  stack of this thread: 0x%llX .. 0x%llX (%llu KB reserved), RSP at 0x%llX = %llu KB used, %llu KB left", (unsigned long long)lo, (unsigned long long)hi, (unsigned long long)((hi - lo) / 1024),
              (unsigned long long)c.Rsp, (unsigned long long)((hi - c.Rsp) / 1024), (unsigned long long)(c.Rsp > lo ? (c.Rsp - lo) / 1024 : 0));
    CrashLogf("  FP state: MXCSR 0x%08lX (normal 0x1F80), x87 control 0x%04X (normal 0x027F)", (unsigned long)c.MxCsr, (unsigned)c.FltSave.ControlWord);

    HexDump("RAX", c.Rax);
    HexDump("RBX", c.Rbx);
    HexDump("RCX", c.Rcx);
    HexDump("RDX", c.Rdx);
    HexDump("RSI", c.Rsi);
    HexDump("RDI", c.Rdi);
    HexDump("R8", c.R8);
    HexDump("R9", c.R9);
    HexDump("R10", c.R10);
    HexDump("R11", c.R11);
    HexDump("R12", c.R12);
    HexDump("R13", c.R13);
    HexDump("R14", c.R14);
    HexDump("R15", c.R15);
    if (ep->ExceptionRecord->ExceptionCode == EXCEPTION_ACCESS_VIOLATION && ep->ExceptionRecord->NumberParameters >= 2)
        HexDump("the faulting address", (DWORD64)ep->ExceptionRecord->ExceptionInformation[1]);
    StackScan(c.Rsp);

    DiagHeapCheck("at the crash", true);
    LogCompileRing();
    LogOtherThreads();
    LogModules();
    CrashLogf("  ==== end of the deep diagnostics ====");
    busy = false;
#else
    (void)ep;
#endif
}
} // namespace

LONG CALLBACK CrashVeh(EXCEPTION_POINTERS* ep)
{
    if (!ep || !ep->ExceptionRecord)
        return EXCEPTION_CONTINUE_SEARCH;
    const DWORD code = ep->ExceptionRecord->ExceptionCode;
    static volatile LONG s_cppLogs = 0;
    const bool           cpp       = code == 0xE06D7363u; // a C++ exception (throw): logged with its stack while inside one of our calls, whether or not it is caught
    if (cpp && (g_nativeDepth <= 0 || InterlockedIncrement(&s_cppLogs) > 12))
        return EXCEPTION_CONTINUE_SEARCH;
    if (!cpp && code != EXCEPTION_ACCESS_VIOLATION && code != EXCEPTION_ILLEGAL_INSTRUCTION && code != EXCEPTION_INT_DIVIDE_BY_ZERO && code != EXCEPTION_PRIV_INSTRUCTION)
        return EXCEPTION_CONTINUE_SEARCH;
    {
        // Only faults in native modules count: a .NET null reference is an access violation too, but in JIT code (no module) or in the runtime itself
        // Inside one of our native entry points (g_nativeDepth > 0) no managed code runs, so a fault at an address that belongs to NO module (or to the .NET runtime) is not a
        // managed null reference: it is native code jumping through a freed object or a garbage function pointer. That is exactly the kind of crash that used to leave no log entry.
        const bool inNative = g_nativeDepth > 0;
        HMODULE    h        = nullptr;
        const bool inModule = GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, reinterpret_cast<LPCSTR>(ep->ExceptionRecord->ExceptionAddress), &h) && h;
        if (!inModule)
        {
            if (!inNative)
                return EXCEPTION_CONTINUE_SEARCH;
        }
        else
        {
            char path[MAX_PATH] = {};
            GetModuleFileNameA(h, path, MAX_PATH);
            const char* base = std::strrchr(path, '\\');
            base             = base ? base + 1 : path;
            if (!inNative && (_strnicmp(base, "coreclr", 7) == 0 || _strnicmp(base, "clrjit", 6) == 0 || _strnicmp(base, "clrgc", 5) == 0))
                return EXCEPTION_CONTINUE_SEARCH;
        }
    }
    if (!cpp && InterlockedIncrement(&g_crashLogs) > 3)
        return EXCEPTION_CONTINUE_SEARCH;

    char where[300];
    DescribeAddress((DWORD64)ep->ExceptionRecord->ExceptionAddress, where, sizeof(where));
    CrashLogf("==== NATIVE EXCEPTION 0x%08lX at %s, stage '%s', thread %lu ====", code, where, g_stage ? g_stage : "?", (unsigned long)GetCurrentThreadId());
    if (code == EXCEPTION_ACCESS_VIOLATION && ep->ExceptionRecord->NumberParameters >= 2)
    {
        const ULONG_PTR kind = ep->ExceptionRecord->ExceptionInformation[0];
        CrashLogf("  %s address 0x%llX", kind == 0 ? "READ of" : (kind == 1 ? "WRITE to" : "EXECUTE of"), (unsigned long long)ep->ExceptionRecord->ExceptionInformation[1]);
    }
#if defined(_M_X64)
    {
        const CONTEXT&           c   = *ep->ContextRecord;
        MEMORY_BASIC_INFORMATION mbi = {};
        CrashLogf("  RIP=0x%llX RSP=0x%llX RAX=0x%llX RCX=0x%llX RDX=0x%llX R8=0x%llX R9=0x%llX", (unsigned long long)c.Rip, (unsigned long long)c.Rsp, (unsigned long long)c.Rax,
                  (unsigned long long)c.Rcx, (unsigned long long)c.Rdx, (unsigned long long)c.R8, (unsigned long long)c.R9);
        if (VirtualQuery(reinterpret_cast<LPCVOID>(c.Rip), &mbi, sizeof(mbi)))
            CrashLogf("  memory at RIP: state 0x%lX protect 0x%lX type 0x%lX (state 0x10000 = FREE, 0x1000 = committed; type 0x20000 = private, 0x40000 = mapped, 0x1000000 = image)", (unsigned long)mbi.State,
                      (unsigned long)mbi.Protect, (unsigned long)mbi.Type);
    }
    CONTEXT ctx = *ep->ContextRecord;
    for (int i = 0; i < 40 && ctx.Rip; ++i)
    {
        DescribeAddress(ctx.Rip, where, sizeof(where));
        CrashLogf("  #%02d %s", i, where);
        DWORD64          base = 0;
        PRUNTIME_FUNCTION fn  = RtlLookupFunctionEntry(ctx.Rip, &base, nullptr);
        if (!fn)
        {
            if (!ctx.Rsp)
                break;
            ctx.Rip = *reinterpret_cast<DWORD64*>(ctx.Rsp);
            ctx.Rsp += 8;
        }
        else
        {
            PVOID   handlerData = nullptr;
            DWORD64 frame       = 0;
            RtlVirtualUnwind(UNW_FLAG_NHANDLER, base, ctx.Rip, fn, &ctx, &handlerData, &frame, nullptr);
        }
    }
#endif
    CrashLogf("  state: %s", g_ctxBuf);
    if (!cpp)
        DeepDump(ep);
    return EXCEPTION_CONTINUE_SEARCH;
}

void InstallCrashDiagnostics()
{
    static bool done = false;
    if (done)
        return;
    done = true;
    if (GetEnvInt("SPARKYEDIT_CRASHLOG", 1) == 0)
        return;
    AddVectoredExceptionHandler(1, CrashVeh);
    if (GetEnvInt("SPARKYEDIT_DRED", 0) != 0) // opt in (SPARKYEDIT_DRED=1); must happen before the device is created
    {
        typedef HRESULT(WINAPI * PFN_GetDebugInterface)(REFIID, void**);
        HMODULE               m   = LoadLibraryA("d3d12.dll");
        PFN_GetDebugInterface get = m ? reinterpret_cast<PFN_GetDebugInterface>(GetProcAddress(m, "D3D12GetDebugInterface")) : nullptr;
        Microsoft::WRL::ComPtr<ID3D12DeviceRemovedExtendedDataSettings> dred;
        if (get && SUCCEEDED(get(IID_PPV_ARGS(&dred))) && dred)
        {
            dred->SetAutoBreadcrumbsEnablement(D3D12_DRED_ENABLEMENT_FORCED_ON);
            dred->SetPageFaultEnablement(D3D12_DRED_ENABLEMENT_FORCED_ON);
        }
    }
}

void DumpDred(ID3D12Device* dev)
{
    Microsoft::WRL::ComPtr<ID3D12DeviceRemovedExtendedData> d;
    if (FAILED(dev->QueryInterface(IID_PPV_ARGS(&d))) || !d)
    {
        CrashLogf("  DRED: not available");
        return;
    }
    D3D12_DRED_PAGE_FAULT_OUTPUT pf = {};
    if (SUCCEEDED(d->GetPageFaultAllocationOutput(&pf)) && pf.PageFaultVA)
    {
        CrashLogf("  DRED: GPU PAGE FAULT at virtual address 0x%llX", (unsigned long long)pf.PageFaultVA);
        for (const D3D12_DRED_ALLOCATION_NODE* n = pf.pHeadExistingAllocationNode; n; n = n->pNext)
            CrashLogf("    live allocation at that address: '%s' (type %d)", n->ObjectNameA ? n->ObjectNameA : "?", (int)n->AllocationType);
        for (const D3D12_DRED_ALLOCATION_NODE* n = pf.pHeadRecentFreedAllocationNode; n; n = n->pNext)
            CrashLogf("    FREED allocation at that address: '%s' (type %d)", n->ObjectNameA ? n->ObjectNameA : "?", (int)n->AllocationType);
    }
    else
        CrashLogf("  DRED: no GPU page fault recorded (a hang / timeout, or a driver crash)");
    D3D12_DRED_AUTO_BREADCRUMBS_OUTPUT bc = {};
    if (SUCCEEDED(d->GetAutoBreadcrumbsOutput(&bc)))
    {
        for (const D3D12_AUTO_BREADCRUMB_NODE* n = bc.pHeadAutoBreadcrumbNode; n; n = n->pNext)
        {
            const UINT last = n->pLastBreadcrumbValue ? *n->pLastBreadcrumbValue : 0;
            if (last > 0 && last < n->BreadcrumbCount) // started and not finished (a list at 0 was only queued behind it)
                CrashLogf("  DRED: command list '%s' did NOT finish: stopped at operation %u of %u (D3D12_AUTO_BREADCRUMB_OP %d)",
                          n->pCommandListDebugNameA ? n->pCommandListDebugNameA : "?", last, n->BreadcrumbCount, n->pCommandHistory ? (int)n->pCommandHistory[last] : -1);
        }
    }
}
#else
thread_local const char* volatile g_stage = "idle";
char                 g_ctxBuf[2048] = {};
thread_local int     g_nativeDepth  = 0;
volatile long        g_crashLogs    = 0;
volatile bool        g_deviceLost   = false;

void CrashLogf(const char* fmt, ...)
{
    char    line[1400];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(line, sizeof(line), fmt, ap);
    va_end(ap);
    std::fprintf(stderr, "[SceneRenderer] %s\n", line);
}

int  DiagCompileBegin(const char* /*name*/, const char* /*source*/, bool /*dxc*/) { return 0; }
void DiagCompileEnd(int /*slot*/) {}
void DiagHeapCheck(const char* /*where*/, bool /*force*/) {}
bool DiagHeapFrameDue() { return false; }
void InstallCrashDiagnostics() {}
#endif
