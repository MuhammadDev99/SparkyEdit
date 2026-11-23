// Checks Native/SceneRenderer/Frame/HalfFloat.h: all 65536 values round trip, ties round to even, specials are right.
// g++ -std=c++17 -O2 -I Native/SceneRenderer/Frame tests/cpp/test_half_float.cpp -o th && ./th   (tests/test_effect_textures.py does it)
#include "HalfFloat.h"
#include <cmath>
#include <cstdio>
int main()
{
    int bad = 0;
    for (uint32_t h = 0; h < 65536; ++h)
    {
        const float f = HalfToFloat((uint16_t)h);
        if (std::isnan(f)) { if (!std::isnan(HalfToFloat(FloatToHalf(f)))) ++bad; continue; }
        if (FloatToHalf(f) != (uint16_t)h) ++bad;
    }
    for (uint32_t h = 0; h < 0x7BFFu; ++h)
    {
        const double mid = ((double)HalfToFloat((uint16_t)h) + (double)HalfToFloat((uint16_t)(h + 1))) * 0.5;
        const float m = (float)mid;
        if ((double)m != mid) continue;
        if (FloatToHalf(m) != ((h & 1u) ? (uint16_t)(h + 1) : (uint16_t)h)) ++bad;
        if (FloatToHalf(std::nextafterf(m, 0.f)) != (uint16_t)h || FloatToHalf(std::nextafterf(m, 1e30f)) != (uint16_t)(h + 1)) ++bad;
    }
    if (FloatToHalf(65504.f) != 0x7BFF || FloatToHalf(65520.f) != 0x7C00 || FloatToHalf(-1e9f) != 0xFC00 || FloatToHalf(-0.f) != 0x8000) ++bad;
    if (HalfToFloat(0x3C00) != 1.f || HalfToFloat(0x0001) != std::ldexp(1.f, -24)) ++bad;
    std::printf(bad ? "FAILED (%d)\n" : "half float: all checks passed\n", bad);
    return bad ? 1 : 0;
}
