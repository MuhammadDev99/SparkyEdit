// Globals.cpp: definitions of the process wide state declared in Globals.h. Split out of the former SceneRenderer.cpp; the code is unchanged.
#include "Internal/Globals.h"

std::string g_lastError;
std::string g_errorTrail; // every Diligent error since the start (the tail), never cleared: g_lastError only keeps the last one, which is often just "Failed to create ..."

void DILIGENT_CALL_TYPE OnDiligentMessage(DEBUG_MESSAGE_SEVERITY severity, const Char* message, const char* function, const char* file, int line)
{
    if (severity >= DEBUG_MESSAGE_SEVERITY_ERROR)
    {
        g_lastError = message ? message : "unknown Diligent error";
        if (function)
            g_lastError += std::string(" (") + function + ")";
        g_errorTrail += std::string(" | ") + (message ? std::string(message).substr(0, 400) : std::string("unknown Diligent error"));
        if (g_errorTrail.size() > 1600)
            g_errorTrail.erase(0, g_errorTrail.size() - 1600);
    }
}

D12Global g_d12; // the one process wide D3D12 device (SR_InitD3D12)

// ---- ray traced bulb shadows: the settings (Scene Settings window -> SR_SetBulbShadows). The environment variables only set the starting values. ----
std::atomic<int> g_bsEnabled{(int)GetEnvInt("SPARKYEDIT_RT_BULBS", 1)};          // 1 = bulbs that cast shadows are ray traced (0: bulbs cast no shadow)
std::atomic<int> g_bsMaxBulbs{(int)GetEnvInt("SPARKYEDIT_RT_MAX_BULBS", 7)};     // how many bulbs are traced at once (1..7); the others cast no shadow
std::atomic<int> g_bsHighQuality{(int)GetEnvInt("SPARKYEDIT_RT_BULB_FULLRES", -1)}; // -1 (default) = follow the RTX shadow quality slider (the Sun and the bulbs share one mask), 1 = always every pixel, 0 = always every 2nd pixel
std::atomic<int> g_bsFoliage{(int)GetEnvInt("SPARKYEDIT_RT_BULB_CUTOUTS", 1)};   // 1 = leaves and grass cast bulb shadows
std::atomic<int> g_bsRays{(int)GetEnvInt("SPARKYEDIT_RT_BULB_RAYS", 1)};         // rays per pixel and bulb (1..4): more = smoother soft shadows
std::atomic<int> g_contactHardening{(int)GetEnvInt("SPARKYEDIT_RT_CONTACT_HARDENING", 1)}; // 1 = the sun's shadow edge stays sharp where it touches its caster (see kMaskUpCS); SR_SetContactHardeningShadows
std::atomic<int> g_sunShadowType{0};    // 0 = RaytracedShadows, 1 = NormalShadows
std::atomic<int> g_lightShadowType{0};  // 0 = RaytracedShadows, 1 = NormalShadows
std::atomic<uint64_t> g_lastSceneViewActiveNs{0};

