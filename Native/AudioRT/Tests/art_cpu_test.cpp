// Runs the kernels of AudioRT.cu on the CPU (ART_CPU_TEST) and checks the acoustics against textbook numbers.
//   g++ -O2 -std=c++17 -DART_CPU_TEST art_cpu_test.cpp -o art_cpu_test && ./art_cpu_test
#include "../AudioRT.cu"
#include <cstdio>

static int fails = 0;
#define CHECK(cond, ...) do { if (!(cond)) { fails++; printf("FAIL: "); printf(__VA_ARGS__); printf("\n"); } else { printf("ok:   "); printf(__VA_ARGS__); printf("\n"); } } while (0)

static void box(std::vector<float>& pos, std::vector<uint32_t>& idx, float x, float y, float z)
{
    float v[8][3] = { {0,0,0},{x,0,0},{x,y,0},{0,y,0},{0,0,z},{x,0,z},{x,y,z},{0,y,z} };
    for (auto& p : v) for (float c : p) pos.push_back(c);
    uint32_t f[12][3] = { {0,1,2},{0,2,3},{4,6,5},{4,7,6},{0,4,5},{0,5,1},{3,2,6},{3,6,7},{0,3,7},{0,7,4},{1,5,6},{1,6,2} };
    for (auto& t : f) for (uint32_t i : t) idx.push_back(i);
}

static ArtMaterial flat(float absorb, float scatter, float transmit)
{
    ArtMaterial m;
    for (int b = 0; b < ART_BANDS; b++) { m.absorb[b] = absorb; m.transmit[b] = transmit; }
    m.scatter = scatter;
    return m;
}

static double energy(const std::vector<float>& x, int a, int b)
{
    double e = 0;
    for (int i = a; i < b && i < (int)x.size(); i++) e += (double)x[i] * x[i];
    return e;
}

// reverberation time from the Schroeder curve, -5 dB to -25 dB, times 3
static double rt60(const std::vector<float>& x, int sr, int from)
{
    std::vector<double> s(x.size() + 1, 0.0);
    for (int i = (int)x.size() - 1; i >= from; i--) s[i] = s[i + 1] + (double)x[i] * x[i];
    double tot = s[from];
    int i5 = -1, i25 = -1;
    for (int i = from; i < (int)x.size(); i++)
    {
        double db = 10.0 * std::log10(std::max(s[i] / tot, 1e-30));
        if (i5 < 0 && db <= -5.0) i5 = i;
        if (i25 < 0 && db <= -25.0) { i25 = i; break; }
    }
    if (i5 < 0 || i25 < 0) return -1;
    return 3.0 * (i25 - i5) / (double)sr;
}

int main()
{
    char name[64];
    CHECK(art_init(0, name, 64) == 0, "init (%s)", name);

    ArtMaterial mats[2] = { flat(0.2f, 1.0f, 0.001f), flat(0.2f, 0.3f, 0.001f) };
    CHECK(art_set_materials(mats, 2) == 0, "materials");

    std::vector<float> pos; std::vector<uint32_t> idx;
    box(pos, idx, 5.0f, 4.0f, 3.0f);
    std::vector<uint8_t> triMat(12, 0);
    int room = art_mesh_create(pos.data(), 8, idx.data(), (int)idx.size(), triMat.data());
    CHECK(room >= 0, "room mesh");

    ArtInstance inst; inst.mesh = room;
    float I[16] = { 1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1 };
    std::memcpy(inst.world, I, sizeof(I));
    ArtEpoch epochs[2];
    epochs[0].instances = &inst; epochs[0].count = 1;
    epochs[1].instances = nullptr; epochs[1].count = 0;

    const int sr = 48000, inFrames = 4800, B = 2400, ir = 57600;
    std::vector<float> mono(inFrames, 0.0f);
    mono[100] = 1.0f;

    ArtKeyframe key = {};
    key.emitterPos[0] = 1; key.emitterPos[1] = 1.5f; key.emitterPos[2] = 1.2f;
    key.emitterFwd[0] = 1;
    key.headPos[0] = 4; key.headPos[1] = 1.5f; key.headPos[2] = 1.7f;
    key.headRight[2] = 1;    // right ear toward +z; the speaker is at lower z -> to the LEFT of the head
    key.epoch = 0;

    ArtJob job = {};
    job.sampleRate = sr; job.inFrames = inFrames; job.keyCount = 1; job.blockFrames = B; job.irFrames = ir;
    job.raysPerKey = 40000; job.maxBounces = 40; job.raytrace = 1; job.alignDirect = 0;
    job.directivity = 0; job.absorptionScale = 1; job.scatterScale = 1; job.transmissionScale = 1; job.airScale = 1;
    job.speedOfSound = 343; job.earSpacing = 0.18f; job.earlySeconds = 0.08f; job.seed = 1234;

    std::vector<float> L(inFrames + ir), R(inFrames + ir);
    CHECK(art_render(&job, &key, epochs, 2, mono.data(), L.data(), R.data(), nullptr) == 0, "room render (%s)", art_last_error());

    float d = std::sqrt(9.0f + 0.25f);
    int direct = 100 + (int)std::lround(d / 343.0 * sr);
    double eDirL = energy(L, direct - 40, direct + 40), eDirR = energy(R, direct - 40, direct + 40);
    printf("direct energy L %.4f R %.4f (free field 1/d^2 = %.4f)\n", eDirL, eDirR, 1.0 / (d * d));
    CHECK(eDirL > eDirR, "speaker on the left: left ear louder");
    CHECK(std::fabs((eDirL + eDirR) / 2.0 / (1.0 / (d * d)) - 1.0) < 0.45, "direct sound follows 1/r^2 (mean of the ears)");

    int lateFrom = 100 + (int)((d / 343.0 + 0.08) * sr);
    double eLate = (energy(L, lateFrom, (int)L.size()) + energy(R, lateFrom, (int)R.size())) / 2.0;
    double expectRatio = 24.5;   // diffuse field theory (Eyring), see the notes in AudioRT.cu
    double ratio = eLate / ((eDirL + eDirR) / 2.0);
    printf("late / direct energy %.1f (theory about %.1f)\n", ratio, expectRatio);
    CHECK(ratio > expectRatio * 0.55 && ratio < expectRatio * 1.6, "reverberant / direct energy ratio is plausible");

    double t60 = rt60(L, sr, 100);
    printf("RT60 (left) = %.3f s (Eyring 0.46, Sabine 0.51)\n", t60);
    CHECK(t60 > 0.33 && t60 < 0.65, "reverberation time matches Sabine / Eyring");

    // scatter 0.3 (mostly mirror like): still a decaying tail with the same order of energy
    key.epoch = 0;
    for (int m = 0; m < 12; m++) triMat[m] = 1;
    int room2 = art_mesh_create(pos.data(), 8, idx.data(), (int)idx.size(), triMat.data());
    inst.mesh = room2;
    std::vector<float> L2(inFrames + ir), R2(inFrames + ir);
    CHECK(art_render(&job, &key, epochs, 2, mono.data(), L2.data(), R2.data(), nullptr) == 0, "mirror-ish room render");
    double e2 = (energy(L2, lateFrom, (int)L2.size()) + energy(R2, lateFrom, (int)R2.size())) / 2.0;
    printf("late energy scatter 0.3: %.3f vs scatter 1.0: %.3f\n", e2, eLate);
    CHECK(e2 > eLate * 0.3 && e2 < eLate * 2.5, "mirror like walls give the same order of reverb energy");

    // free field, direct only, time variant path (3 keys)
    job.raytrace = 0; job.keyCount = 3; job.alignDirect = 1;
    ArtKeyframe keys3[3] = { key, key, key };
    keys3[0].epoch = keys3[1].epoch = keys3[2].epoch = 1;
    std::vector<float> m2(inFrames, 0.0f);
    for (int i = 0; i < inFrames; i++) m2[i] = std::sin(2.0f * 3.14159265f * 1000.0f * i / sr);   // 1 kHz tone
    CHECK(art_render(&job, keys3, epochs, 2, m2.data(), L2.data(), R2.data(), nullptr) == 0, "free field, 3 keyframes");
    double rms = 0; int cnt = 0;
    for (int i = 1500; i < 3500; i++) { rms += (double)L2[i] * L2[i]; cnt++; }
    rms = std::sqrt(rms / cnt);
    double expect = (1.0 / d) * std::sqrt(0.5) * (std::sqrt(1.0 + headShadow(4) * 0.0));   // tone amplitude 1 -> rms 0.707 / d (the source is almost straight ahead of the head: ar is tiny)
    printf("1 kHz tone rms %.4f, expected about %.4f\n", rms, expect);
    CHECK(std::fabs(rms / expect - 1.0) < 0.2, "time variant convolution keeps the level (windows add to 1)");

    art_shutdown();
    printf("%s\n", fails ? "SOME TESTS FAILED" : "ALL TESTS PASSED");
    return fails ? 1 : 0;
}
