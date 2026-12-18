// Api/DevFrames.cpp: Linux zero-copy video layers. The VideoDecoder leaves the NV12 picture in VRAM (a CUDA allocation exported as an opaque fd). Here that
// allocation is imported into the renderer's own Vulkan device as a VkBuffer (once per allocation, then cached), and every picture is copied from it into the
// layer's Y (R8) and UV (RG8) textures on the GPU. Nothing crosses PCIe: the CPU never sees a pixel. The colour conversion stays in the layer shader, so effects,
// blends and transitions work unchanged. Anything that fails returns 0 and the caller falls back to SR_AddLayer with host pixels.

#include "Internal/RendererContext.h"

#if VULKAN_SUPPORTED && !defined(_WIN32)

#include <algorithm>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <dlfcn.h>
#include <mutex>
#include <unistd.h>
#include <unordered_map>
#include <vulkan/vulkan.h>

namespace
{
struct DevImport
{
    VkBuffer               Buf = VK_NULL_HANDLE;
    VkDeviceMemory         Mem = VK_NULL_HANDLE;
    RefCntAutoPtr<IBuffer> Wrapped;
    uint64_t               Size = 0;
};

struct VkFns
{
    PFN_vkGetDeviceProcAddr                 getDeviceProcAddr = nullptr;
    PFN_vkCreateBuffer                      createBuffer = nullptr;
    PFN_vkDestroyBuffer                     destroyBuffer = nullptr;
    PFN_vkGetBufferMemoryRequirements       getBufMemReq = nullptr;
    PFN_vkAllocateMemory                    allocateMemory = nullptr;
    PFN_vkFreeMemory                        freeMemory = nullptr;
    PFN_vkBindBufferMemory                  bindBufferMemory = nullptr;
    PFN_vkGetPhysicalDeviceMemoryProperties getMemProps = nullptr;
    PFN_vkGetPhysicalDeviceProperties2      getProps2 = nullptr;
    bool                                    ok = false;
};

struct RendererVk
{
    VkDevice         Dev = VK_NULL_HANDLE;
    VkPhysicalDevice Phys = VK_NULL_HANDLE;
    VkFns            F;
    std::unordered_map<uint64_t, DevImport> Imports;
    bool             Disabled = false; // an import failed once: stop trying, the host path takes over
};

std::mutex                                        g_mutex;
std::unordered_map<const SRRenderer*, RendererVk> g_state;

bool LoadFns(RefCntAutoPtr<IRenderDeviceVk>& dev, VkFns& f)
{
    static void* lib = dlopen("libvulkan.so.1", RTLD_NOW | RTLD_LOCAL);
    if (!lib)
        return false;
    auto gipa = reinterpret_cast<PFN_vkGetInstanceProcAddr>(dlsym(lib, "vkGetInstanceProcAddr"));
    if (!gipa)
        return false;
    VkInstance inst = dev->GetVkInstance();
    VkDevice   d    = dev->GetVkDevice();
    f.getDeviceProcAddr = reinterpret_cast<PFN_vkGetDeviceProcAddr>(gipa(inst, "vkGetDeviceProcAddr"));
    f.getMemProps       = reinterpret_cast<PFN_vkGetPhysicalDeviceMemoryProperties>(gipa(inst, "vkGetPhysicalDeviceMemoryProperties"));
    f.getProps2         = reinterpret_cast<PFN_vkGetPhysicalDeviceProperties2>(gipa(inst, "vkGetPhysicalDeviceProperties2"));
    if (!f.getDeviceProcAddr || !f.getMemProps || !f.getProps2)
        return false;
#define LOAD(member, name) f.member = reinterpret_cast<PFN_##name>(f.getDeviceProcAddr(d, #name)); if (!f.member) return false
    LOAD(createBuffer, vkCreateBuffer);
    LOAD(destroyBuffer, vkDestroyBuffer);
    LOAD(getBufMemReq, vkGetBufferMemoryRequirements);
    LOAD(allocateMemory, vkAllocateMemory);
    LOAD(freeMemory, vkFreeMemory);
    LOAD(bindBufferMemory, vkBindBufferMemory);
#undef LOAD
    f.ok = true;
    return true;
}

// Finds (or sets up) the per-renderer state. Null when the renderer is not Vulkan or zero-copy cannot work on it.
RendererVk* StateOf(SRRenderer* r)
{
    if (!r || !r->Vk || !r->Device)
        return nullptr;
    auto it = g_state.find(r);
    if (it != g_state.end())
        return it->second.Disabled ? nullptr : &it->second;

    RefCntAutoPtr<IRenderDeviceVk> dev(r->Device, IID_RenderDeviceVk);
    if (!dev)
        return nullptr;
    RendererVk st;
    st.Dev  = dev->GetVkDevice();
    st.Phys = dev->GetVkPhysicalDevice();
    if (!LoadFns(dev, st.F))
        st.Disabled = true;
    auto res = g_state.emplace(r, std::move(st));
    return res.first->second.Disabled ? nullptr : &res.first->second;
}

bool Import(SRRenderer* r, RendererVk& st, int fd, uint64_t devId, uint64_t allocSize)
{
    const VkFns& f = st.F;

    VkExternalMemoryBufferCreateInfo eb = {VK_STRUCTURE_TYPE_EXTERNAL_MEMORY_BUFFER_CREATE_INFO};
    eb.handleTypes = VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT;
    VkBufferCreateInfo bi = {VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO};
    bi.pNext       = &eb;
    bi.size        = allocSize;
    bi.usage       = VK_BUFFER_USAGE_TRANSFER_SRC_BIT;
    bi.sharingMode = VK_SHARING_MODE_EXCLUSIVE;

    DevImport imp;
    imp.Size = allocSize;
    if (f.createBuffer(st.Dev, &bi, nullptr, &imp.Buf) != VK_SUCCESS)
        return false;

    VkMemoryRequirements mr = {};
    f.getBufMemReq(st.Dev, imp.Buf, &mr);

    VkPhysicalDeviceMemoryProperties mp = {};
    f.getMemProps(st.Phys, &mp);
    uint32_t type = UINT32_MAX;
    for (uint32_t i = 0; i < mp.memoryTypeCount; ++i)
        if ((mr.memoryTypeBits & (1u << i)) && (mp.memoryTypes[i].propertyFlags & VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT))
        {
            type = i;
            break;
        }
    if (type == UINT32_MAX)
    {
        f.destroyBuffer(st.Dev, imp.Buf, nullptr);
        return false;
    }

    const int owned = dup(fd); // the decoder keeps its fd; a successful import takes ownership of this copy
    if (owned < 0)
    {
        f.destroyBuffer(st.Dev, imp.Buf, nullptr);
        return false;
    }
    VkImportMemoryFdInfoKHR imf = {VK_STRUCTURE_TYPE_IMPORT_MEMORY_FD_INFO_KHR};
    imf.handleType = VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT;
    imf.fd         = owned;
    VkMemoryAllocateInfo mai = {VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
    mai.pNext           = &imf;
    mai.allocationSize  = mr.size;
    mai.memoryTypeIndex = type;
    if (f.allocateMemory(st.Dev, &mai, nullptr, &imp.Mem) != VK_SUCCESS)
    {
        close(owned); // not consumed on failure
        f.destroyBuffer(st.Dev, imp.Buf, nullptr);
        return false;
    }
    if (f.bindBufferMemory(st.Dev, imp.Buf, imp.Mem, 0) != VK_SUCCESS)
    {
        f.freeMemory(st.Dev, imp.Mem, nullptr);
        f.destroyBuffer(st.Dev, imp.Buf, nullptr);
        return false;
    }

    RefCntAutoPtr<IRenderDeviceVk> dev(r->Device, IID_RenderDeviceVk);
    BufferDesc bd;
    bd.Name      = "Sparky decoder NV12";
    bd.Size      = allocSize;
    bd.Usage     = USAGE_DEFAULT;
    bd.BindFlags = BIND_NONE;
    dev->CreateBufferFromVulkanResource(imp.Buf, bd, RESOURCE_STATE_COPY_SOURCE, &imp.Wrapped);
    if (!imp.Wrapped)
    {
        f.freeMemory(st.Dev, imp.Mem, nullptr);
        f.destroyBuffer(st.Dev, imp.Buf, nullptr);
        return false;
    }
    static bool announced = false;
    if (!announced)
    {
        announced = true;
        std::fprintf(stderr, "[SceneRenderer] zero-copy: decoder pictures are imported into Vulkan (%llu KB per picture buffer), no CPU copies\n", (unsigned long long)(allocSize / 1024));
    }
    st.Imports.emplace(devId, std::move(imp));
    return true;
}
} // namespace

// 1 when this renderer can import decoder pictures: a Vulkan renderer on the same GPU as the decoder (uuid16 = the decoder's GPU UUID, vd_device_uuid).
// Any other case (D3D, another GPU, the extension missing): 0, and the caller keeps using host pixels (SR_AddLayer).
SR_API int SR_DevFramesSupported(SRRenderer* r, const unsigned char* uuid16)
{
    if (!r || !uuid16)
        return 0;
    const char* off = std::getenv("SPARKYEDIT_ZERO_COPY");
    if (off && off[0] == '0')
        return 0;
    std::lock_guard<std::mutex> lock(g_mutex);
    RendererVk* st = StateOf(r);
    if (!st)
        return 0;
    VkPhysicalDeviceIDProperties idp = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_ID_PROPERTIES};
    VkPhysicalDeviceProperties2  p2  = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2};
    p2.pNext = &idp;
    st->F.getProps2(st->Phys, &p2);
    return std::memcmp(idp.deviceUUID, uuid16, 16) == 0 ? 1 : 0;
}

// Zero-copy NV12 layer. fd / devId / allocSize / pitch / uvOffset come from VdDevFrame. Queues the draw like SR_AddLayer. Returns 0 on any failure (nothing queued).
SR_API int SR_AddLayerDevNv12(SRRenderer* r, int slotIndex, int fd, uint64_t devId, uint64_t allocSize, int w, int h, unsigned pitch, unsigned uvOffset, const float* model, float opacity)
{
    if (!r || !model || w <= 0 || h <= 0 || slotIndex < 0 || slotIndex > 64 || fd < 0 || pitch < (unsigned)w || (pitch & 1u))
        return 0;
    const int cw = (w + 1) / 2, ch = (h + 1) / 2;
    if ((uint64_t)uvOffset + (uint64_t)pitch * (uint64_t)ch > allocSize || (uint64_t)pitch * (uint64_t)h > uvOffset)
        return 0;

    RefCntAutoPtr<IBuffer> src;
    {
        std::lock_guard<std::mutex> lock(g_mutex);
        RendererVk* st = StateOf(r);
        if (!st)
            return 0;
        auto it = st->Imports.find(devId);
        if (it == st->Imports.end())
        {
            if (!Import(r, *st, fd, devId, allocSize))
            {
                st->Disabled = true; // do not retry every frame: the host path is used from now on
                std::fprintf(stderr, "[SceneRenderer] zero-copy import failed, using host copies\n");
                return 0;
            }
            it = st->Imports.find(devId);
        }
        src = it->second.Wrapped;
    }

    CtxLock ctxLock; // UpdateTexture runs on the shared immediate context
    if ((int)r->Slots.size() <= slotIndex)
        r->Slots.resize(slotIndex + 1);
    Slot& s = r->Slots[slotIndex];
    if (!r->EnsureSlot(s, w, h, SR_NV12))
        return 0;

    Box               yBox{0, (Uint32)w, 0, (Uint32)h};
    TextureSubResData yData;
    yData.pSrcBuffer = src.RawPtr();
    yData.SrcOffset  = 0;
    yData.Stride     = pitch; // R8: one byte per texel, so the row length in texels is pitch
    r->Ctx->UpdateTexture(s.TexA, 0, 0, yBox, yData, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);

    Box               uvBox{0, (Uint32)cw, 0, (Uint32)ch};
    TextureSubResData uvData;
    uvData.pSrcBuffer = src.RawPtr();
    uvData.SrcOffset  = uvOffset;
    uvData.Stride     = pitch; // bytes per row; RG8 texels are 2 bytes, so the row length in texels is pitch / 2
    r->Ctx->UpdateTexture(s.TexB, 0, 0, uvBox, uvData, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);

    s.Hd     = h >= 720 || w >= 1280;
    s.SrcVer = ++r->SrcCounter;

    DrawCmd cmd;
    cmd.Slot  = slotIndex;
    cmd.SrcId = s.SrcVer;
    std::memcpy(cmd.Model.m, model, sizeof(float) * 16);
    cmd.Opacity = std::clamp(opacity, 0.f, 1.f);
    r->Draws.push_back(cmd);
    return 1;
}

// Called from SR_Destroy: drops the imports of this renderer (the buffers before the device goes away).
void SparkyReleaseDevFrames(SRRenderer* r)
{
    std::lock_guard<std::mutex> lock(g_mutex);
    auto it = g_state.find(r);
    if (it == g_state.end())
        return;
    RendererVk& st = it->second;
    for (auto& kv : st.Imports)
    {
        kv.second.Wrapped.Release();
        if (st.F.ok)
        {
            st.F.destroyBuffer(st.Dev, kv.second.Buf, nullptr);
            st.F.freeMemory(st.Dev, kv.second.Mem, nullptr);
        }
    }
    g_state.erase(it);
}

#else

SR_API int SR_DevFramesSupported(SRRenderer*, const unsigned char*) { return 0; }
SR_API int SR_AddLayerDevNv12(SRRenderer*, int, int, uint64_t, uint64_t, int, int, unsigned, unsigned, const float*, float) { return 0; }
void SparkyReleaseDevFrames(SRRenderer*) {}

#endif
