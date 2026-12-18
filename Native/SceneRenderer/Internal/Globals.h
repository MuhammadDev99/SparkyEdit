// Globals.h: the few pieces of process wide state (shared by every renderer window). Declared here, defined in Globals.cpp.
// Everything that belongs to ONE renderer lives in the context (RendererContext.h), not here.
#pragma once
#include "Internal/Common.h"

// ---- error text: g_lastError is what SR_LastError returns; g_errorTrail keeps the tail of every Diligent error since the start
extern std::string g_lastError;
extern std::string g_errorTrail;
void DILIGENT_CALL_TYPE OnDiligentMessage(DEBUG_MESSAGE_SEVERITY severity, const Char* message, const char* function, const char* file, int line); // the Diligent debug message callback: fills the two strings above

// ---------------------------------------------------------------- the process-wide D3D12 device (SR_InitD3D12)
// Every D3D12 renderer (camera viewer, scene viewer) and every still-image texture lives on this ONE device and queue, so a decoder picture is
// imported once and one consumer fence covers all the frames that read it.
struct D12Global
{
    bool                                  Ready = false;
    RefCntAutoPtr<IRenderDevice>          Device;
    RefCntAutoPtr<IDeviceContext>         Ctx;
#ifdef _WIN32
    RefCntAutoPtr<IRenderDeviceD3D12>     Dev12;
    Microsoft::WRL::ComPtr<ID3D12Fence>   Producer;        // the decoder's fence (opened from its shared handle): signalled after every converted picture
    Microsoft::WRL::ComPtr<ID3D12Fence>   Consumer;        // ours (shared): signalled after every frame that read decoder pictures
    HANDLE                                ConsumerHandle = nullptr;
#endif
    uint64_t                              ConsumerValue  = 0;   // last value signalled on Consumer
    std::atomic<uint64_t>                 LastSignalled{0};     // the same, readable from any thread (SR_LastConsumerValue)

    void Reset()
    {
        Ready = false;
#ifdef _WIN32
        Dev12.Release();
        Producer.Reset();
        Consumer.Reset();
        if (ConsumerHandle)
            CloseHandle(ConsumerHandle);
        ConsumerHandle = nullptr;
#endif
        Ctx.Release();
        Device.Release();
        ConsumerValue  = 0;
        LastSignalled.store(0);
    }
};
extern D12Global g_d12;

// ---- ray traced bulb shadows: the settings (Scene Settings window -> SR_SetBulbShadows). The environment variables only set the starting values. ----
extern std::atomic<int> g_bsEnabled;          // 1 = bulbs that cast shadows are ray traced (0: bulbs cast no shadow)
extern std::atomic<int> g_bsMaxBulbs;     // how many bulbs are traced at once (1..7); the others cast no shadow
extern std::atomic<int> g_bsHighQuality; // -1 (default) = follow the RTX shadow quality slider (the Sun and the bulbs share one mask), 1 = always every pixel, 0 = always every 2nd pixel
extern std::atomic<int> g_bsFoliage;   // 1 = leaves and grass cast bulb shadows
extern std::atomic<int> g_bsRays;         // rays per pixel and bulb (1..4): more = smoother soft shadows
extern std::atomic<int> g_contactHardening; // 1 = the sun's shadow edge stays sharp where it touches its caster (see kMaskUpCS); SR_SetContactHardeningShadows
extern std::atomic<int> g_sunShadowType;    // 0 = RaytracedShadows, 1 = NormalShadows (SR_SetShadowTypes)
extern std::atomic<int> g_lightShadowType;  // 0 = RaytracedShadows, 1 = NormalShadows (SR_SetShadowTypes)
extern std::atomic<uint64_t> g_lastSceneViewActiveNs; // timestamp (SparkyPerf::NowNs) of the last dynamic Scene Viewer frame, so a secondary preview window can step down while interacting

