// CPU smoke run of the live stream (not a test suite): g++ -O2 -std=c++17 -DART_CPU_TEST stream_smoke.cpp -o stream_smoke
#include "../AudioRT.cu"
#include <cstdio>

static void box(std::vector<float>& pos, std::vector<uint32_t>& idx, float x, float y, float z)
{
    float v[8][3] = { {0,0,0},{x,0,0},{x,y,0},{0,y,0},{0,0,z},{x,0,z},{x,y,z},{0,y,z} };
    for (auto& p : v) for (float c : p) pos.push_back(c);
    uint32_t f[12][3] = { {0,1,2},{0,2,3},{4,6,5},{4,7,6},{0,4,5},{0,5,1},{3,2,6},{3,6,7},{0,3,7},{0,7,4},{1,5,6},{1,6,2} };
    for (auto& t : f) for (uint32_t i : t) idx.push_back(i);
}

int main()
{
    char name[64];
    if (art_init(0, name, 64) != 0) { printf("init failed\n"); return 1; }
    ArtMaterial mat;
    for (int b = 0; b < 8; b++) { mat.absorb[b] = 0.2f; mat.transmit[b] = 0.001f; }
    mat.scatter = 0.3f;
    art_set_materials(&mat, 1);
    std::vector<float> pos; std::vector<uint32_t> idx;
    box(pos, idx, 6.0f, 3.0f, 5.0f);
    int room = art_mesh_create(pos.data(), 8, idx.data(), (int)idx.size(), nullptr);
    ArtInstance inst; inst.mesh = room;
    for (int i = 0; i < 16; i++) inst.world[i] = (i % 5 == 0) ? 1.0f : 0.0f;

    ArtStreamParams sp; std::memset(&sp, 0, sizeof(sp));
    sp.sampleRate = 48000; sp.hop = 1024; sp.irFrames = 12000; sp.maxBounces = 16; sp.raytrace = 1;
    sp.absorptionScale = 1; sp.scatterScale = 1; sp.transmissionScale = 1; sp.airScale = 1; sp.speedOfSound = 343; sp.earSpacing = 0.18f; sp.earlySeconds = 0.08f; sp.seed = 7;
    int h = art_stream_create(&sp);
    if (h < 0) { printf("create failed: %s\n", art_last_error()); return 1; }
    if (art_stream_set_scene(h, &inst, 1) != 0) { printf("scene failed: %s\n", art_last_error()); return 1; }

    const int B = 1024, hops = 14;
    std::vector<float> src(B * (hops + 4), 0.0f);
    src[5000] = 1.0f;
    art_stream_push_source(h, 0, src.data(), (int)src.size());

    ArtStreamStep st; std::memset(&st, 0, sizeof(st));
    st.hop = 0; st.srcPos0 = 0; st.delay0 = 0; st.delay1 = 0; st.flags = 1; st.rays = 3000;
    float e[3] = { 1.5f, 1.4f, 2.0f }, hd[3] = { 4.0f, 1.4f, 2.0f };   // 2.5 m apart: the direct sound is at the impulse, delay set to 0 (aligned)
    std::memcpy(st.key.emitterPos, e, 12); st.key.emitterFwd[0] = 1; std::memcpy(st.key.headPos, hd, 12); st.key.headRight[2] = 1;
    if (art_stream_reset(h, &st, 0) != 0) { printf("reset failed: %s\n", art_last_error()); return 1; }

    std::vector<float> L, R;
    std::vector<float> bl(B), br(B);
    for (int k = 0; k < hops; k++)
    {
        st.hop = k; st.srcPos0 = (double)k * B; st.flags = k == 5 ? 1 : (k == 8 ? 2 : 0);   // a re-trace and a head turn on the way (crossfades)
        if (art_stream_step(h, &st) != 0) { printf("step failed: %s\n", art_last_error()); return 1; }
        ArtStreamResult r;
        int c = art_stream_collect(h, 1, bl.data(), br.data(), &r);
        if (c != 1) { printf("collect failed %d: %s\n", c, art_last_error()); return 1; }
        L.insert(L.end(), bl.begin(), bl.end()); R.insert(R.end(), br.begin(), br.end());
    }
    bool finite = true; int pk = 0; float pv = 0;
    for (size_t i = 0; i < L.size(); i++) { if (!std::isfinite(L[i]) || !std::isfinite(R[i])) finite = false; if (std::fabs(L[i]) > pv) { pv = std::fabs(L[i]); pk = (int)i; } }
    double eDirect = 0, eLate = 0;
    for (int i = pk - 8; i < pk + 8; i++) eDirect += (double)L[i] * L[i];
    for (int i = pk + 400; i < pk + 8000 && i < (int)L.size(); i++) eLate += (double)L[i] * L[i];
    printf("finite=%d  peak at %d (impulse at 5000)  value %.4f (1/d = %.4f)\n", finite ? 1 : 0, pk, pv, 1.0f / 2.5f);
    printf("direct energy %.5f, reverb energy after it %.5f\n", eDirect, eLate);
    art_stream_destroy(h);
    art_shutdown();
    return 0;
}
