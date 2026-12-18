// only_gpu.c - LD_PRELOAD shim: make the NVIDIA user-space stack see ONLY the GPU(s) we can actually use.
//
// Why: with driver 570+ (here 595.99.02) libnvcuvid asks the resource manager for ALL attached GPUs
// (RM control cmd 0x201, NV0000_CTRL_CMD_GPU_GET_ATTACHED_IDS), tries to peer-init with the ones it cannot
// open (the MSI 3090 at 04:00.0, /dev/nvidia1, root:msi-gpu 0660) and then fails every NVDEC call with
// CUDA_ERROR_NO_DEVICE. We let the ioctl run, then drop the unusable GPUs from the returned id list.
//
// Which GPU is kept:  ONLY_GPU_BUS=2b (hex PCI bus, e.g. the ASUS card), otherwise every GPU whose
// /dev/nvidiaN node this user can open for read+write.   ONLY_GPU_DEBUG=1 logs to stderr.
//
// Build: gcc -O2 -shared -fPIC only_gpu.c -o only_gpu.so -ldl
#define _GNU_SOURCE
#include <dirent.h>
#include <dlfcn.h>
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <unistd.h>

typedef struct {                       // NVOS54_PARAMETERS (NV_ESC_RM_CONTROL)
    uint32_t hClient, hObject, cmd, flags;
    void* params __attribute__((aligned(8)));
    uint32_t paramsSize, status;
} RmControl;

#define NV_ESC_RM_CONTROL 0x2A
#define CMD_GPU_GET_ATTACHED_IDS 0x201
#define MAX_GPUS 32
#define INVALID_ID 0xFFFFFFFFu

static int dbg = -1;
static void logf_(const char* fmt, ...) {
    if (dbg < 0) { const char* e = getenv("ONLY_GPU_DEBUG"); dbg = (e && *e && *e != '0'); }
    if (!dbg) return;
    va_list ap; va_start(ap, fmt); fputs("[only_gpu] ", stderr); vfprintf(stderr, fmt, ap); fputc('\n', stderr); va_end(ap);
}

static int keep_bus[MAX_GPUS], keep_n = -1;

static void load_keep(void) {
    if (keep_n >= 0) return;
    keep_n = 0;
    const char* want = getenv("ONLY_GPU_BUS");
#ifdef DEFAULT_GPU_BUS
    if (!want || !*want) want = DEFAULT_GPU_BUS;   // compiled in: this POC only ever sees the ASUS card (PCI bus 2b)
#endif
    if (want && *want) { keep_bus[keep_n++] = (int)strtol(want, NULL, 16); logf_("forced bus 0x%02x", keep_bus[0]); return; }
    DIR* d = opendir("/proc/driver/nvidia/gpus");
    if (!d) return;
    struct dirent* e;
    while ((e = readdir(d)) && keep_n < MAX_GPUS) {
        unsigned dom, bus, slot, fn;
        if (e->d_name[0] == '.' || sscanf(e->d_name, "%x:%x:%x.%x", &dom, &bus, &slot, &fn) != 4) continue;
        char p[320]; snprintf(p, sizeof p, "/proc/driver/nvidia/gpus/%s/information", e->d_name);
        FILE* f = fopen(p, "r"); if (!f) continue;
        char line[256]; int minor = -1;
        while (fgets(line, sizeof line, f)) if (sscanf(line, "Device Minor: %d", &minor) == 1) break;
        fclose(f);
        if (minor < 0) continue;
        char node[48]; snprintf(node, sizeof node, "/dev/nvidia%d", minor);
        int ok = access(node, R_OK | W_OK) == 0;
        logf_("%s minor %d %s", e->d_name, minor, ok ? "usable" : "NOT usable");
        if (ok) keep_bus[keep_n++] = (int)bus;
    }
    closedir(d);
}

static int (*real_ioctl)(int, unsigned long, ...);

static int filter(int ret, unsigned long req, void* arg) {
    if (ret != 0 || _IOC_NR(req) != NV_ESC_RM_CONTROL || _IOC_SIZE(req) != sizeof(RmControl) || !arg) return ret;
    RmControl* c = (RmControl*)arg;
    if (c->cmd != CMD_GPU_GET_ATTACHED_IDS || c->status != 0 || !c->params) return ret;
    load_keep();
    if (keep_n <= 0) return ret;
    uint32_t* ids = (uint32_t*)c->params, out[MAX_GPUS];
    int n = 0, total = 0;
    for (int i = 0; i < MAX_GPUS && ids[i] != INVALID_ID; ++i) {
        ++total;
        int bus = (int)((ids[i] >> 8) & 0xFF), keep = 0;
        for (int k = 0; k < keep_n; ++k) keep |= (keep_bus[k] == bus);
        logf_("gpuId 0x%x (bus 0x%02x): %s", ids[i], bus, keep ? "keep" : "hide");
        if (keep) out[n++] = ids[i];
    }
    if (n == 0 || n == total) return ret;          // nothing matched or nothing to hide: leave untouched
    for (int i = 0; i < MAX_GPUS; ++i) ids[i] = i < n ? out[i] : INVALID_ID;
    logf_("attached GPUs %d -> %d", total, n);
    return ret;
}

int ioctl(int fd, unsigned long req, ...) {
    if (!real_ioctl) real_ioctl = dlsym(RTLD_NEXT, "ioctl");
    va_list ap; va_start(ap, req); void* arg = va_arg(ap, void*); va_end(ap);
    return filter(real_ioctl(fd, req, arg), req, arg);
}
