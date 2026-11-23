// Drives AudioRT's stream API exactly like SpatialLive.cs does (segment-time source, delay carry, AlignDirect reference, reset with preroll after a seek). CPU harness.
#include "../AudioRT.cu"
#include <cstdio>
#include <cmath>

static const int B = 1024, SR = 48000;
struct V { float x, y, z; };
static V spk(long long s) { float t = (float)s / SR; return { -30.0f + 20.0f * t, 0.0f, 3.0f }; }   // 20 m/s along x, passes the head (at 0,0,0) at t = 1.5 s, 3 m to the side
static V head(long long) { return { 0, 0, 0 }; }
static double distAt(long long s) { V a = spk(s), h = head(s); return std::sqrt((a.x-h.x)*(a.x-h.x) + (a.y-h.y)*(a.y-h.y) + (a.z-h.z)*(a.z-h.z)); }

struct Run
{
    int h; double carry = 0; bool carryValid = false; double dref;
    std::vector<float> out;   // left, from firstHop on
    long long first;
};

static void key(ArtKeyframe& k, long long s)
{
    V a = spk(s), h = head(s);
    k.emitterPos[0] = a.x; k.emitterPos[1] = a.y; k.emitterPos[2] = a.z; k.emitterFwd[0] = 1; k.emitterFwd[1] = 0; k.emitterFwd[2] = 0;
    k.headPos[0] = h.x; k.headPos[1] = h.y; k.headPos[2] = h.z; k.headRight[0] = 1; k.headRight[1] = 0; k.headRight[2] = 0; k.epoch = 0; k.pad = 0;
}

static double delayAt(Run& r, long long s) { return distAt(s) / 343.0 * SR - r.dref; }

static int run(int raytrace, long long startHop, long long endHop, Run& r, const std::vector<float>& tone)
{
    ArtStreamParams sp; std::memset(&sp, 0, sizeof(sp));
    sp.sampleRate = SR; sp.hop = B; sp.irFrames = 16384; sp.maxBounces = 8; sp.raytrace = raytrace;
    sp.absorptionScale = 1; sp.scatterScale = 1; sp.transmissionScale = 1; sp.airScale = 1; sp.speedOfSound = 343; sp.earSpacing = 0.18f; sp.earlySeconds = 0.08f; sp.seed = 5;
    r.h = art_stream_create(&sp);
    if (r.h < 0) { printf("create: %s\n", art_last_error()); return 1; }
    r.dref = distAt(0) / 343.0 * SR;
    r.first = startHop;
    long long s0 = startHop * B;
    int P = (16384 + B - 1) / B;
    int preroll = (int)std::min<long long>(startHop, P);
    double d0 = delayAt(r, s0);
    long long pushStart = std::max<long long>(0, s0 - (long long)(preroll + 1) * B - (long long)std::ceil(std::fabs(d0)) - 64);
    long long pushed = pushStart;
    auto ensure = [&](long long end)
    {
        while (pushed < end)
        {
            std::vector<float> buf(4096, 0.0f);
            for (int i = 0; i < 4096; i++) { long long n = pushed + i; if (n >= 0 && n < (long long)tone.size()) buf[i] = tone[n]; }
            if (art_stream_push_source(r.h, pushed, buf.data(), 4096) != 0) { printf("push: %s\n", art_last_error()); return false; }
            pushed += 4096;
        }
        return true;
    };
    if (!ensure(s0 + 2LL * B + 64 + (long long)std::ceil(std::max(0.0, -d0)))) return 1;
    ArtStreamStep st; std::memset(&st, 0, sizeof(st));
    st.hop = startHop; st.srcPos0 = (double)s0; st.delay0 = d0; st.delay1 = d0; st.flags = 1; st.rays = 2000; key(st.key, s0);
    if (art_stream_reset(r.h, &st, preroll) != 0) { printf("reset: %s\n", art_last_error()); return 1; }
    V tracedS = spk(s0);
    std::vector<float> bl(B), br(B);
    for (long long hop = startHop; hop < endHop; hop++)
    {
        long long a = hop * B, b = a + B;
        double d_0 = r.carryValid ? r.carry : delayAt(r, a), d_1 = delayAt(r, b);
        r.carry = d_1; r.carryValid = true;
        if (!ensure(b + 64 + (long long)std::ceil(std::max(0.0, -std::min(d_0, d_1))))) return 1;
        V s = spk(a); float dd = std::sqrt((s.x-tracedS.x)*(s.x-tracedS.x) + (s.z-tracedS.z)*(s.z-tracedS.z));
        int flags = 0; if (dd > 0.02f) { flags = 1; tracedS = s; }
        ArtStreamStep step; std::memset(&step, 0, sizeof(step));
        step.hop = hop; step.srcPos0 = (double)a; step.delay0 = d_0; step.delay1 = d_1; step.flags = flags; step.rays = 2000; key(step.key, a);
        if (art_stream_step(r.h, &step) != 0) { printf("step %lld: %s\n", hop, art_last_error()); return 1; }
        ArtStreamResult res;
        int c = art_stream_collect(r.h, 1, bl.data(), br.data(), &res);
        if (c != 1 || res.hop != hop) { printf("collect %d hop %lld/%lld: %s\n", c, res.hop, hop, art_last_error()); return 1; }
        r.out.insert(r.out.end(), bl.begin(), bl.end());
    }
    art_stream_destroy(r.h);
    return 0;
}

static double freqOf(const std::vector<float>& x, size_t a, size_t n)   // from zero crossings
{
    int z = 0; for (size_t i = a + 1; i < a + n; i++) if ((x[i-1] < 0) != (x[i] < 0)) z++;
    return z / 2.0 / (n / (double)SR);
}

int main()
{
    char name[64]; if (art_init(0, name, 64) != 0) { printf("init failed\n"); return 1; }
    ArtMaterial mat; for (int b = 0; b < 8; b++) { mat.absorb[b] = 0.2f; mat.transmit[b] = 0.001f; } mat.scatter = 0.3f; art_set_materials(&mat, 1);

    const long long hops = 80;   // 1.7 s
    std::vector<float> tone(B * (hops + 8));
    for (size_t i = 0; i < tone.size(); i++) tone[i] = 0.5f * std::sin(2.0 * M_PI * 1000.0 * i / SR);

    Run full; if (run(0, 0, hops, full, tone)) return 1;
    bool fin = true; for (float v : full.out) if (!std::isfinite(v)) fin = false;
    // Doppler: before the pass (t < 1.5 s = hop 70) the source approaches at v*cos(theta); after, it recedes. Measure the pitch of the output at two points
    double fA = freqOf(full.out, 10 * B, 8 * B), fB = freqOf(full.out, 70 * B, 8 * B);
    printf("direct only, finite=%d: pitch early (approaching) %.1f Hz, late (just passed) %.1f Hz (source 1000 Hz)\n", fin ? 1 : 0, fA, fB);
    // expected: f = 1000 / (1 + vr/c); early vr = -20*cos ~ -19.4 (approaching) -> ~1060; late vr ~ +3 -> ~991
    // seek: restart at hop 40 with preroll and compare with the continuous run
    Run seek; if (run(0, 40, hops, seek, tone)) return 1;
    double err = 0, ref = 0; for (size_t i = 0; i < seek.out.size(); i++) { double a = seek.out[i], b = full.out[(size_t)(40 * B) + i]; err += (a-b)*(a-b); ref += b*b; }
    printf("seek at hop 40 vs continuous run (direct only): relative error %.3e\n", std::sqrt(err / ref));
    Run rt; if (run(1, 0, 40, rt, tone)) return 1;
    bool fin2 = true; for (float v : rt.out) if (!std::isfinite(v)) fin2 = false;
    Run rts; if (run(1, 20, 40, rts, tone)) return 1;
    double e2 = 0, r2 = 0; for (size_t i = 0; i < rts.out.size(); i++) { double a = rts.out[i], b = rt.out[(size_t)(20 * B) + i]; e2 += (a-b)*(a-b); r2 += b*b; }
    printf("ray traced, finite=%d; seek at hop 20 vs continuous: relative error %.3e\n", fin2 ? 1 : 0, std::sqrt(e2 / r2));
    art_shutdown();
    return 0;
}
