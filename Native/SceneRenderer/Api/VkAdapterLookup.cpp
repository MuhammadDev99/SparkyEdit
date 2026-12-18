// Api/VkAdapterLookup.cpp: selects the configured Vulkan GPU by PCI slot (SPARKYEDIT_VK_PCI_SLOT) for Diligent
// and exports a lightweight Vulkan instance layer (VK_LAYER_SPARKY_device_select) that rotates the chosen GPU
// to physicalDevices[0] so every Vulkan consumer in the process (Diligent, Veldrid, Avalonia) uses the same card.

#include "Internal/RendererContext.h"

#if VULKAN_SUPPORTED && !defined(_WIN32)

#include <algorithm>
#include <cctype>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <dlfcn.h>
#include <mutex>
#include <string>
#include <unistd.h>
#include <unordered_map>
#include <vector>
#include <vulkan/vk_layer.h>
#include <vulkan/vulkan.h>

namespace
{
struct PciSlot
{
    uint32_t domain   = 0;
    uint32_t bus      = 0;
    uint32_t device   = 0;
    uint32_t function = 0;
};

bool ParsePciSlot(const char* text, PciSlot& out)
{
    if (!text || !*text)
        return false;

    std::string s(text);
    while (!s.empty() && std::isspace(static_cast<unsigned char>(s.front())))
        s.erase(s.begin());
    while (!s.empty() && std::isspace(static_cast<unsigned char>(s.back())))
        s.pop_back();
    if (s.empty())
        return false;

    // Accept "DDDD:BB:DD.F" or "BB:DD.F".
    unsigned d = 0, b = 0, dev = 0, fn = 0;
    if (std::sscanf(s.c_str(), "%x:%x:%x.%x", &d, &b, &dev, &fn) == 4)
    {
        out = {d, b, dev, fn};
        return true;
    }
    if (std::sscanf(s.c_str(), "%x:%x.%x", &b, &dev, &fn) == 3)
    {
        out = {0, b, dev, fn};
        return true;
    }
    return false;
}

bool GetConfiguredPciSlot(PciSlot& out)
{
    return ParsePciSlot(std::getenv("SPARKYEDIT_VK_PCI_SLOT"), out);
}

bool MatchesPciSlot(
    VkInstance                           instance,
    PFN_vkGetPhysicalDeviceProperties2   pfnGetProps2,
    VkPhysicalDevice                     phys,
    const PciSlot&                       want,
    std::string*                         outName = nullptr)
{
    if (!pfnGetProps2)
        return false;
    (void)instance;

    VkPhysicalDevicePCIBusInfoPropertiesEXT pciInfo{};
    pciInfo.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PCI_BUS_INFO_PROPERTIES_EXT;

    VkPhysicalDeviceProperties2 props2{};
    props2.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2;
    props2.pNext = &pciInfo;

    pfnGetProps2(phys, &props2);

    if (outName)
        *outName = props2.properties.deviceName;

    return pciInfo.pciDomain == want.domain &&
           pciInfo.pciBus == want.bus &&
           pciInfo.pciDevice == want.device &&
           pciInfo.pciFunction == want.function;
}

std::mutex& LayerMutex()
{
    static std::mutex m;
    return m;
}

std::unordered_map<VkInstance, PFN_vkGetInstanceProcAddr>& InstanceDispatch()
{
    static std::unordered_map<VkInstance, PFN_vkGetInstanceProcAddr> map;
    return map;
}

PFN_vkGetInstanceProcAddr GetNextGipa(VkInstance instance)
{
    std::lock_guard<std::mutex> lock(LayerMutex());
    auto it = InstanceDispatch().find(instance);
    return it != InstanceDispatch().end() ? it->second : nullptr;
}
} // namespace

// ---------------------------------------------------------------- presentation check
//
// Diligent's swap chain only works when the graphics queue of the chosen GPU can present to the window ("Selected physical device does not support
// present capability"; Diligent does not look for another queue or GPU). On a machine with more than one GPU the card the person picked (or the
// first discrete card) is often NOT the card that drives the X screen, so the viewer died with "Failed to create the swap chain (CreateSwapChainVk)".
// So the adapter is chosen among the GPUs that can present to the X display; a chosen card that cannot is replaced (and the reason logged).
// SPARKYEDIT_VK_NO_PRESENT_CHECK=1 turns the check off.

namespace
{
using PFN_XOpenDisplay         = void* (*)(const char*);
using PFN_XCloseDisplay        = int (*)(void*);
using PFN_XDefaultScreen       = int (*)(void*);
using PFN_XDefaultVisual       = void* (*)(void*, int);
using PFN_XVisualIDFromVisual  = unsigned long (*)(void*);
using PFN_XlibPresentSupport   = VkBool32 (*)(VkPhysicalDevice, uint32_t, void*, unsigned long); // vkGetPhysicalDeviceXlibPresentationSupportKHR (Display*, VisualID)

// A private connection to the X server ($DISPLAY) used only to ask the Vulkan driver which GPUs can present to its default visual.
struct XProbe
{
    void*            Lib     = nullptr;
    void*            Display = nullptr;
    unsigned long    Visual  = 0;
    PFN_XCloseDisplay Close  = nullptr;

    bool Open()
    {
        if (const char* off = std::getenv("SPARKYEDIT_VK_NO_PRESENT_CHECK"); off && *off && off[0] != '0')
            return false;
        Lib = dlopen("libX11.so.6", RTLD_LAZY | RTLD_LOCAL);
        if (!Lib)
            return false;
        auto open   = reinterpret_cast<PFN_XOpenDisplay>(dlsym(Lib, "XOpenDisplay"));
        Close       = reinterpret_cast<PFN_XCloseDisplay>(dlsym(Lib, "XCloseDisplay"));
        auto screen = reinterpret_cast<PFN_XDefaultScreen>(dlsym(Lib, "XDefaultScreen"));
        auto visual = reinterpret_cast<PFN_XDefaultVisual>(dlsym(Lib, "XDefaultVisual"));
        auto vid    = reinterpret_cast<PFN_XVisualIDFromVisual>(dlsym(Lib, "XVisualIDFromVisual"));
        if (!open || !Close || !screen || !visual || !vid)
            return false;
        Display = open(nullptr);
        if (!Display)
            return false;
        void* v = visual(Display, screen(Display));
        Visual  = v ? vid(v) : 0;
        return Visual != 0;
    }

    ~XProbe()
    {
        if (Display && Close)
            Close(Display);
        if (Lib)
            dlclose(Lib);
    }
};
} // namespace

uint32_t SparkySelectVulkanAdapterId()
{
    PciSlot want{};
    const bool hasWant = GetConfiguredPciSlot(want);

    void* lib = dlopen("libvulkan.so.1", RTLD_LAZY | RTLD_LOCAL);
    if (!lib)
        return DEFAULT_ADAPTER_ID;

    auto pfnGipa = reinterpret_cast<PFN_vkGetInstanceProcAddr>(dlsym(lib, "vkGetInstanceProcAddr"));
    if (!pfnGipa)
    {
        dlclose(lib);
        return DEFAULT_ADAPTER_ID;
    }

    auto pfnCreateInstance = reinterpret_cast<PFN_vkCreateInstance>(pfnGipa(VK_NULL_HANDLE, "vkCreateInstance"));
    if (!pfnCreateInstance)
    {
        dlclose(lib);
        return DEFAULT_ADAPTER_ID;
    }

    // Match Diligent's VulkanUtilities::Instance extensions so implicit layers (like VK_LAYER_MESA_device_select
    // on Wayland) produce the exact same vkEnumeratePhysicalDevices ordering in both instances.
    std::vector<const char*> instanceExts;
    bool                     hasSurface = false;
    bool                     hasXlib    = false;
    if (auto pfnEnumExts = reinterpret_cast<PFN_vkEnumerateInstanceExtensionProperties>(
            pfnGipa(VK_NULL_HANDLE, "vkEnumerateInstanceExtensionProperties")))
    {
        uint32_t extCount = 0;
        if (pfnEnumExts(nullptr, &extCount, nullptr) == VK_SUCCESS && extCount > 0)
        {
            std::vector<VkExtensionProperties> avail(extCount);
            if (pfnEnumExts(nullptr, &extCount, avail.data()) == VK_SUCCESS)
            {
                auto hasExt = [&](const char* name) {
                    for (uint32_t i = 0; i < extCount; ++i)
                        if (std::strcmp(avail[i].extensionName, name) == 0)
                            return true;
                    return false;
                };
                if (hasExt("VK_KHR_surface"))
                {
                    hasSurface = true;
                    instanceExts.push_back("VK_KHR_surface");
                    if (hasExt("VK_KHR_wayland_surface"))
                        instanceExts.push_back("VK_KHR_wayland_surface");
                    if (hasExt("VK_KHR_xlib_surface"))
                    {
                        hasXlib = true;
                        instanceExts.push_back("VK_KHR_xlib_surface");
                    }
                    if (hasExt("VK_KHR_xcb_surface"))
                        instanceExts.push_back("VK_KHR_xcb_surface");
                }
                if (hasExt("VK_KHR_get_physical_device_properties2"))
                    instanceExts.push_back("VK_KHR_get_physical_device_properties2");
            }
        }
    }

    XProbe xprobe;
    bool   canCheckPresent = hasSurface && hasXlib && xprobe.Open();

    VkApplicationInfo appInfo{};
    appInfo.sType      = VK_STRUCTURE_TYPE_APPLICATION_INFO;
    appInfo.apiVersion = VK_API_VERSION_1_1;

    VkInstanceCreateInfo ici{};
    ici.sType            = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO;
    ici.pApplicationInfo = &appInfo;

    VkInstance instance = VK_NULL_HANDLE;
    if (!instanceExts.empty())
    {
        ici.enabledExtensionCount   = static_cast<uint32_t>(instanceExts.size());
        ici.ppEnabledExtensionNames = instanceExts.data();
        if (pfnCreateInstance(&ici, nullptr, &instance) != VK_SUCCESS || instance == VK_NULL_HANDLE)
        {
            instance                    = VK_NULL_HANDLE;
            canCheckPresent             = false;
            ici.enabledExtensionCount   = 0;
            ici.ppEnabledExtensionNames = nullptr;
        }
    }
    if (instance == VK_NULL_HANDLE &&
        (pfnCreateInstance(&ici, nullptr, &instance) != VK_SUCCESS || instance == VK_NULL_HANDLE))
    {
        dlclose(lib);
        return DEFAULT_ADAPTER_ID;
    }

    uint32_t selected = DEFAULT_ADAPTER_ID;
    auto pfnDestroyInstance = reinterpret_cast<PFN_vkDestroyInstance>(pfnGipa(instance, "vkDestroyInstance"));
    auto pfnEnumDevs        = reinterpret_cast<PFN_vkEnumeratePhysicalDevices>(pfnGipa(instance, "vkEnumeratePhysicalDevices"));
    auto pfnGetProps2       = reinterpret_cast<PFN_vkGetPhysicalDeviceProperties2>(pfnGipa(instance, "vkGetPhysicalDeviceProperties2"));
    auto pfnQueueFamilies   = reinterpret_cast<PFN_vkGetPhysicalDeviceQueueFamilyProperties>(pfnGipa(instance, "vkGetPhysicalDeviceQueueFamilyProperties"));
    auto pfnXlibPresent     = reinterpret_cast<PFN_XlibPresentSupport>(pfnGipa(instance, "vkGetPhysicalDeviceXlibPresentationSupportKHR"));
    if (!pfnQueueFamilies || !pfnXlibPresent)
        canCheckPresent = false;

    if (pfnEnumDevs && pfnGetProps2)
    {
        uint32_t count = 0;
        if (pfnEnumDevs(instance, &count, nullptr) == VK_SUCCESS && count > 0)
        {
            std::vector<VkPhysicalDevice> devs(count);
            if (pfnEnumDevs(instance, &count, devs.data()) == VK_SUCCESS)
            {
                struct Info
                {
                    std::string Name;
                    bool        Discrete = false;
                    bool        Present  = true; // unknown counts as "can present"
                };
                std::vector<Info> info(count);
                int               wanted = -1;
                for (uint32_t i = 0; i < count; ++i)
                {
                    std::string devName;
                    if (hasWant && wanted < 0 && MatchesPciSlot(instance, pfnGetProps2, devs[i], want, &devName))
                        wanted = static_cast<int>(i);

                    VkPhysicalDeviceProperties2 p2{};
                    p2.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2;
                    pfnGetProps2(devs[i], &p2);
                    info[i].Name     = p2.properties.deviceName;
                    info[i].Discrete = p2.properties.deviceType == VK_PHYSICAL_DEVICE_TYPE_DISCRETE_GPU;

                    if (canCheckPresent)
                    {
                        // Diligent presents from its main queue: the first family with graphics + compute (else the first with graphics)
                        uint32_t nq = 0;
                        pfnQueueFamilies(devs[i], &nq, nullptr);
                        std::vector<VkQueueFamilyProperties> qf(nq);
                        if (nq)
                            pfnQueueFamilies(devs[i], &nq, qf.data());
                        int family = -1;
                        for (uint32_t q = 0; q < nq && family < 0; ++q)
                            if ((qf[q].queueFlags & VK_QUEUE_GRAPHICS_BIT) && (qf[q].queueFlags & VK_QUEUE_COMPUTE_BIT))
                                family = static_cast<int>(q);
                        for (uint32_t q = 0; q < nq && family < 0; ++q)
                            if (qf[q].queueFlags & VK_QUEUE_GRAPHICS_BIT)
                                family = static_cast<int>(q);
                        info[i].Present = family >= 0 && pfnXlibPresent(devs[i], static_cast<uint32_t>(family), xprobe.Display, xprobe.Visual) != VK_FALSE;
                    }
                    std::fprintf(stderr, "[SceneRenderer] Vulkan adapter %u: %s (%s%s)\n", i, info[i].Name.c_str(),
                        info[i].Discrete ? "discrete" : "other", canCheckPresent ? (info[i].Present ? ", can present to the X display" : ", CANNOT present to the X display") : "");
                }

                // Best GPU that can present: a discrete one first (what Diligent picks by default), then any.
                int best = -1;
                for (uint32_t i = 0; i < count; ++i)
                    if (info[i].Present && (best < 0 || (info[i].Discrete && !info[static_cast<size_t>(best)].Discrete)))
                        best = static_cast<int>(i);

                if (wanted >= 0)
                {
                    if (info[static_cast<size_t>(wanted)].Present || best < 0)
                    {
                        selected = static_cast<uint32_t>(wanted);
                        std::fprintf(stderr, "[SceneRenderer] Vulkan adapter %u selected for PCI %04x:%02x:%02x.%x (%s)\n",
                            selected, want.domain, want.bus, want.device, want.function, info[static_cast<size_t>(wanted)].Name.c_str());
                    }
                    else
                    {
                        selected = static_cast<uint32_t>(best);
                        std::fprintf(stderr,
                            "[SceneRenderer] The chosen GPU (%s, PCI %04x:%02x:%02x.%x) cannot present to the X display, so the viewer is drawn by adapter %u (%s) instead. "
                            "Pick the GPU that drives the monitor in Settings to avoid this.\n",
                            info[static_cast<size_t>(wanted)].Name.c_str(), want.domain, want.bus, want.device, want.function, selected, info[static_cast<size_t>(best)].Name.c_str());
                    }
                }
                else if (best >= 0 && count > 1)
                {
                    bool anyBlocked = false;
                    for (uint32_t i = 0; i < count; ++i)
                        anyBlocked = anyBlocked || !info[i].Present;
                    if (anyBlocked) // otherwise keep Diligent's own default
                    {
                        selected = static_cast<uint32_t>(best);
                        std::fprintf(stderr, "[SceneRenderer] Vulkan adapter %u (%s) selected: it can present to the X display.\n", selected, info[static_cast<size_t>(best)].Name.c_str());
                    }
                }
            }
        }
    }

    if (pfnDestroyInstance)
        pfnDestroyInstance(instance, nullptr);
    dlclose(lib);
    return selected;
}

// ---------------------------------------------------------------- Vulkan layer exports

extern "C" {

__attribute__((visibility("default"))) VKAPI_ATTR VkResult VKAPI_CALL SparkyLayer_CreateInstance(
    const VkInstanceCreateInfo*  pCreateInfo,
    const VkAllocationCallbacks* pAllocator,
    VkInstance*                  pInstance)
{
    auto* chainInfo = const_cast<VkLayerInstanceCreateInfo*>(
        reinterpret_cast<const VkLayerInstanceCreateInfo*>(pCreateInfo ? pCreateInfo->pNext : nullptr));
    while (chainInfo && !(chainInfo->sType == VK_STRUCTURE_TYPE_LOADER_INSTANCE_CREATE_INFO &&
                          chainInfo->function == VK_LAYER_LINK_INFO))
    {
        chainInfo = const_cast<VkLayerInstanceCreateInfo*>(
            reinterpret_cast<const VkLayerInstanceCreateInfo*>(chainInfo->pNext));
    }
    if (!chainInfo || !chainInfo->u.pLayerInfo)
        return VK_ERROR_INITIALIZATION_FAILED;

    PFN_vkGetInstanceProcAddr nextGipa = chainInfo->u.pLayerInfo->pfnNextGetInstanceProcAddr;
    chainInfo->u.pLayerInfo            = chainInfo->u.pLayerInfo->pNext;

    auto nextCreate = reinterpret_cast<PFN_vkCreateInstance>(nextGipa(VK_NULL_HANDLE, "vkCreateInstance"));
    if (!nextCreate)
        return VK_ERROR_INITIALIZATION_FAILED;

    VkResult res = nextCreate(pCreateInfo, pAllocator, pInstance);
    if (res == VK_SUCCESS && pInstance && *pInstance != VK_NULL_HANDLE)
    {
        std::lock_guard<std::mutex> lock(LayerMutex());
        InstanceDispatch()[*pInstance] = nextGipa;
    }
    return res;
}

__attribute__((visibility("default"))) VKAPI_ATTR void VKAPI_CALL SparkyLayer_DestroyInstance(
    VkInstance                   instance,
    const VkAllocationCallbacks* pAllocator)
{
    PFN_vkGetInstanceProcAddr nextGipa = nullptr;
    {
        std::lock_guard<std::mutex> lock(LayerMutex());
        auto it = InstanceDispatch().find(instance);
        if (it != InstanceDispatch().end())
        {
            nextGipa = it->second;
            InstanceDispatch().erase(it);
        }
    }
    if (nextGipa)
    {
        if (auto nextDestroy = reinterpret_cast<PFN_vkDestroyInstance>(nextGipa(instance, "vkDestroyInstance")))
            nextDestroy(instance, pAllocator);
    }
}

__attribute__((visibility("default"))) VKAPI_ATTR VkResult VKAPI_CALL SparkyLayer_EnumeratePhysicalDevices(
    VkInstance        instance,
    uint32_t*         pPhysicalDeviceCount,
    VkPhysicalDevice* pPhysicalDevices)
{
    PFN_vkGetInstanceProcAddr nextGipa = GetNextGipa(instance);
    if (!nextGipa)
        return VK_ERROR_INITIALIZATION_FAILED;

    auto nextEnum = reinterpret_cast<PFN_vkEnumeratePhysicalDevices>(nextGipa(instance, "vkEnumeratePhysicalDevices"));
    if (!nextEnum)
        return VK_ERROR_INITIALIZATION_FAILED;

    VkResult res = nextEnum(instance, pPhysicalDeviceCount, pPhysicalDevices);
    if ((res == VK_SUCCESS || res == VK_INCOMPLETE) &&
        pPhysicalDevices != nullptr &&
        pPhysicalDeviceCount != nullptr &&
        *pPhysicalDeviceCount > 1)
    {
        PciSlot want{};
        if (GetConfiguredPciSlot(want))
        {
            auto pfnGetProps2 = reinterpret_cast<PFN_vkGetPhysicalDeviceProperties2>(
                nextGipa(instance, "vkGetPhysicalDeviceProperties2"));
            if (!pfnGetProps2)
                pfnGetProps2 = reinterpret_cast<PFN_vkGetPhysicalDeviceProperties2>(
                    nextGipa(instance, "vkGetPhysicalDeviceProperties2KHR"));
            if (pfnGetProps2)
            {
                for (uint32_t i = 0; i < *pPhysicalDeviceCount; ++i)
                {
                    if (MatchesPciSlot(instance, pfnGetProps2, pPhysicalDevices[i], want))
                    {
                        if (i > 0)
                            std::rotate(pPhysicalDevices, pPhysicalDevices + i, pPhysicalDevices + i + 1);
                        break;
                    }
                }
            }
        }
    }
    return res;
}

__attribute__((visibility("default"))) VKAPI_ATTR PFN_vkVoidFunction VKAPI_CALL SparkyLayer_GetInstanceProcAddr(
    VkInstance  instance,
    const char* pName)
{
    if (!pName)
        return nullptr;
    if (std::strcmp(pName, "vkGetInstanceProcAddr") == 0)
        return reinterpret_cast<PFN_vkVoidFunction>(SparkyLayer_GetInstanceProcAddr);
    if (std::strcmp(pName, "vkCreateInstance") == 0)
        return reinterpret_cast<PFN_vkVoidFunction>(SparkyLayer_CreateInstance);
    if (std::strcmp(pName, "vkDestroyInstance") == 0)
        return reinterpret_cast<PFN_vkVoidFunction>(SparkyLayer_DestroyInstance);
    if (std::strcmp(pName, "vkEnumeratePhysicalDevices") == 0)
        return reinterpret_cast<PFN_vkVoidFunction>(SparkyLayer_EnumeratePhysicalDevices);

    PFN_vkGetInstanceProcAddr nextGipa = GetNextGipa(instance);
    return nextGipa ? nextGipa(instance, pName) : nullptr;
}

__attribute__((visibility("default"))) VKAPI_ATTR VkResult VKAPI_CALL SparkyLayer_NegotiateLoaderLayerInterfaceVersion(
    VkNegotiateLayerInterface* pVersionStruct)
{
    if (!pVersionStruct || pVersionStruct->sType != LAYER_NEGOTIATE_INTERFACE_STRUCT)
        return VK_ERROR_INITIALIZATION_FAILED;

    if (pVersionStruct->loaderLayerInterfaceVersion > 2)
        pVersionStruct->loaderLayerInterfaceVersion = 2;

    pVersionStruct->pfnGetInstanceProcAddr       = SparkyLayer_GetInstanceProcAddr;
    pVersionStruct->pfnGetDeviceProcAddr         = nullptr;
    pVersionStruct->pfnGetPhysicalDeviceProcAddr = nullptr;
    return VK_SUCCESS;
}

} // extern "C"

const char* SparkyFindDxCompilerPath()
{
    static std::string s_path;
    static std::once_flag s_once;
    std::call_once(s_once, []() {
        Dl_info info{};
        if (dladdr(reinterpret_cast<const void*>(&SparkyFindDxCompilerPath), &info) != 0 && info.dli_fname)
        {
            std::string dir(info.dli_fname);
            const size_t slash = dir.find_last_of('/');
            if (slash != std::string::npos)
            {
                std::string local = dir.substr(0, slash + 1) + "libdxcompiler.so";
                if (access(local.c_str(), R_OK) == 0)
                {
                    s_path = local;
                    return;
                }
            }
        }
        const char* sys = "/usr/lib/dxc/libdxcompiler.so";
        if (access(sys, R_OK) == 0)
            s_path = sys;
    });
    return s_path.empty() ? nullptr : s_path.c_str();
}

#else

uint32_t SparkySelectVulkanAdapterId()
{
    return DEFAULT_ADAPTER_ID;
}

const char* SparkyFindDxCompilerPath()
{
    return nullptr;
}

#endif
