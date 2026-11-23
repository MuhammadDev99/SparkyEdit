// Shaders/DepthMeshUse.h: the kill switch of the depth mesh (Stage 10 of the VFX unlock plan).
//   SparkyDepthMeshEnabled()  false when SPARKYEDIT_FX_DEPTHMESH is off (or 0 / false): no grid pipeline is built, SR_DepthGridSupported answers 0, every 3D picture stays the flat quad.
//   kDepthGridMaxCells        the largest grid side the renderer accepts.
#pragma once
#include "Internal/Common.h"

inline bool SparkyDepthMeshEnabled()
{
    static const bool on = []() {
        char        buf[16] = {};
        const DWORD n       = GetEnvironmentVariableA("SPARKYEDIT_FX_DEPTHMESH", buf, (DWORD)sizeof(buf));
        if (n == 0 || n >= sizeof(buf))
            return true;
        return !(_stricmp(buf, "off") == 0 || _stricmp(buf, "0") == 0 || _stricmp(buf, "false") == 0);
    }();
    return on;
}

inline constexpr int kDepthGridMaxCells = 1024;
