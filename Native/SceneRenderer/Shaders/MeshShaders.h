// MeshShaders.h: HLSL source strings (kMeshCommon, kMeshVS, kMeshPS, kMeshSampleBase, kMeshPS2, kMeshDepthPS). Split out of the former SceneRenderer.cpp; the code is unchanged.
// Header only: each string is `inline constexpr`, so every module that compiles it shares one copy.
#pragma once

// ---- meshes ----
// Shared by both stages. Matrices are row-major like everywhere else (row vector * matrix).
inline constexpr const char* kMeshCommon = R"(
cbuffer MeshConstants
{
    float4x4 g_World;
    float4x4 g_Normal;  // inverse transpose of g_World's 3x3
    float4x4 g_Camera;  // world -> clip (perspective fold and view-projection already multiplied in)
    float4   g_Color;   // rgb: albedo, a: opacity
    float4   g_Params;  // x: checker pattern, y: edge lines, z: specular strength, w: shininess
    float4   g_Eye;     // xyz: camera position, w: 1 = perspective camera, 0 = orthographic (view vector is +Z)
    float4   g_WarpOn;  // x: 1 = corner pin (the 8 box corners below deform the mesh), 0 = the mesh is drawn as is
    float4   g_Warp[8]; // xyz: where the box corner ends up, in the mesh's own space (box -0.5..0.5). Order: front TL TR BR BL (z = +0.5), back TL TR BR BL (z = -0.5)
    float4   g_Flags;   // y: 1 = depth pre pass (see main); x: 1 = unlit (no light interaction: the albedo / texture is output as it is, e.g. a skybox);
                        // z: 1 = the ray traced sun's visibility comes from the shadow mask (g_RtMask) instead of rays traced here
    float4   g_Crop;    // Crop on a 3D object: the part of the box cut away, x left, y top, z right, w bottom (fractions 0..1 of the box's width / height, mesh space, +Y up). 0 = nothing cut
    float4   g_Pbr;     // x: 1 = PBR active, y: metallic, z: roughness, w: normalStrength
    float4   g_PbrColor;    // rgb: linear base color, w: uvTiling
    float4   g_PbrEmissive; // rgb: linear emissive * strength, w: aoStrength
    float4   g_PbrMaps;     // x: hasAlbedo, y: hasMetallic, z: hasRoughness, w: bitmask (1=normal, 2=ao, 4=emissive, 8=opacity)
    float4   g_PbrExtra;    // x: opacity (0..1)
};

// The distances of a vertex (mesh space, box -0.5..0.5) to the four cut planes of g_Crop: the vertex shaders output them as SV_ClipDistance, so the GPU clips the triangles at the planes
// (the cut is in the geometry: no pixel exists there, nothing is written to the colour or the depth). A side with nothing cut gets 1, never a clip.
float4 CropDistances(float3 ip)
{
    float a = ip.x + 0.5;
    float b = 0.5 - ip.y;
    return float4(g_Crop.x > 0.0 ? a - g_Crop.x : 1.0,
                  g_Crop.z > 0.0 ? (1.0 - g_Crop.z) - a : 1.0,
                  g_Crop.y > 0.0 ? b - g_Crop.y : 1.0,
                  g_Crop.w > 0.0 ? (1.0 - g_Crop.w) - b : 1.0);
}
)";

inline constexpr const char* kMeshVS = R"(
struct VSIn
{
    float3 Pos : ATTRIB0;
    float3 Nrm : ATTRIB1;
    float2 UV  : ATTRIB2;
};

struct VSOut
{
    float4 Clip : SV_POSITION;
    float3 WPos : TEXCOORD0;
    float3 WNrm : TEXCOORD1;
    float2 UV   : TEXCOORD2;
    float4 CropD : SV_ClipDistance0;
};

void main(in VSIn i, out VSOut o)
{
    precise float3 pos = i.Pos; // `precise` here and in the depth only vertex shaders (kMeshDepthVS / kMeshDepthCutoutVS): the pre pass depth must match this one bit for bit
    float3 nrm = i.Nrm;

    if (g_WarpOn.x > 0.5)
    {
        // CORNER PIN on a 3D object: the unit box is bent by moving its 8 corners (trilinear). a: left -> right, b: top -> bottom, c: back -> front.
        float a = i.Pos.x + 0.5;
        float b = 0.5 - i.Pos.y;
        float c = i.Pos.z + 0.5;
        float ia = 1.0 - a, ib = 1.0 - b, ic = 1.0 - c;

        float3 f00 = g_Warp[0].xyz, f10 = g_Warp[1].xyz, f11 = g_Warp[2].xyz, f01 = g_Warp[3].xyz; // front: TL TR BR BL
        float3 k00 = g_Warp[4].xyz, k10 = g_Warp[5].xyz, k11 = g_Warp[6].xyz, k01 = g_Warp[7].xyz; // back:  TL TR BR BL

        float3 front = ia * ib * f00 + a * ib * f10 + a * b * f11 + ia * b * f01;
        float3 back  = ia * ib * k00 + a * ib * k10 + a * b * k11 + ia * b * k01;
        pos = lerp(back, front, c);

        // The slopes of the bend along x (a), y (-b) and z (c): the normal is turned with the inverse transpose of that Jacobian
        float3 frontDa = ib * (f10 - f00) + b * (f11 - f01);
        float3 backDa  = ib * (k10 - k00) + b * (k11 - k01);
        float3 frontDb = ia * (f01 - f00) + a * (f11 - f10);
        float3 backDb  = ia * (k01 - k00) + a * (k11 - k10);
        float3 j0 = lerp(backDa, frontDa, c);
        float3 j1 = -lerp(backDb, frontDb, c);
        float3 j2 = front - back;

        float3 n = i.Nrm.x * cross(j1, j2) + i.Nrm.y * cross(j2, j0) + i.Nrm.z * cross(j0, j1);
        float  det = dot(j0, cross(j1, j2));
        n *= (det < 0.0 ? -1.0 : 1.0);
        nrm = dot(n, n) > 1e-12 ? normalize(n) : i.Nrm;
    }

    precise float4 wp = mul(float4(pos, 1.0), g_World);
    o.WPos = wp.xyz;
    o.WNrm = mul(float4(nrm, 0.0), g_Normal).xyz;
    o.UV   = i.UV;
    precise float4 clipPos = mul(wp, g_Camera);
    o.Clip = clipPos;
    o.CropD = CropDistances(i.Pos);
}
)";

inline constexpr const char* kMeshPS = R"(
cbuffer LightConstants
{
    float4 g_Ambient;        // rgb
    float4 g_LightCount;     // x: number of lights
    float4 g_LightVec[8];    // xyz: direction TOWARD the light (type 0) or world position (type 1), w: type
    float4 g_LightColor[8];  // rgb: colour * intensity, w: range (point lights)
    float4   g_Fidelity;     // x: specular highlight multiplier (y, z, w unused)
    float4   g_RtInfo;       // ray traced sun shadow: x: index of the light traced (-1 = none), y: tan of the sun's half angle (penumbra), z: bias scale, w: strength 0..1
    float4   g_RtInfo2;      // ray traced sun, measuring variants (SR_SetRayTracedShadowsMode): x: rays per pixel in a penumbra (1, 4 or 12), y: 1 = adaptive (4 rays first, the other 8 only where those disagree),
                             // z: cut out test: 0 bilinear alpha, 1 one texel, 2 every candidate rejected (no alpha reads), 3 every candidate accepted (no alpha reads)
    float4   g_RtBulbA;      // ray traced bulbs: slot + 1 (1..7) = light 0..3 is a point light traced with rays, 0 = not traced
    float4   g_RtBulbB;      // the same for lights 4..7
    float4   g_RtBulbInfo;   // x: size of the bulb's glowing ball as a fraction of its Range (the penumbra), y: rays per pixel (1..4), z: 1 = bulb rays see the cut out parts too (one texel alpha, at most 8 candidates), w: strength 0..1
    float4   g_SmInfo;       // normal sun shadow map: x light index (-1 none), y strength (0..1), z bias scale, w softness (0..1)
    float4   g_SmSplits;     // xyz: max distance from eye for cascades 0, 1, 2; w: 1.0 / resolution
    float4   g_SmTexelWorld; // xyz: world-space texel size for cascades 0, 1, 2; w: 0
    float4x4 g_SmLightVP[3]; // world -> light clip space for cascades 0..2
};

Texture2DArray         g_SunShadowMap;
SamplerComparisonState g_SunShadowSampler;

Texture2D    g_PbrAlbedo;
Texture2D    g_PbrMetallic;
Texture2D    g_PbrRoughness;
Texture2D    g_PbrNormal;
Texture2D    g_PbrAo;
Texture2D    g_PbrEmissiveTex;
Texture2D    g_PbrOpacityTex;
SamplerState g_PbrSampler;

float3 PbrPerturbNormal(float3 N, float3 V, float2 uv, float3 mapN, float strength)
{
    float3 dp1 = ddx(V);
    float3 dp2 = ddy(V);
    float2 duv1 = ddx(uv);
    float2 duv2 = ddy(uv);
    float3 dp2perp = cross(dp2, N);
    float3 dp1perp = cross(N, dp1);
    float3 T = dp2perp * duv1.x + dp1perp * duv2.x;
    float3 B = dp2perp * duv1.y + dp1perp * duv2.y;
    float invmax = rsqrt(max(dot(T, T), dot(B, B)) + 1e-10);
    float3x3 TBN = float3x3(T * invmax, B * invmax, N);
    float3 nts = mapN * 2.0 - 1.0;
    nts.xy *= strength;
    return normalize(mul(nts, TBN));
}

float PbrD_GGX(float ndh, float a2)
{
    float d = (ndh * a2 - ndh) * ndh + 1.0;
    return a2 / max(3.14159265 * d * d, 1e-6);
}

float PbrG_SchlickGGX(float ndv, float k)
{
    return ndv / max(ndv * (1.0 - k) + k, 1e-5);
}

float3 PbrF_Schlick(float cosTheta, float3 F0)
{
    return F0 + (1.0 - F0) * pow(saturate(1.0 - cosTheta), 5.0);
}

float3 PbrF_SchlickRoughness(float cosTheta, float3 F0, float roughness)
{
    return F0 + (max(float3(1.0 - roughness, 1.0 - roughness, 1.0 - roughness), F0) - F0) * pow(saturate(1.0 - cosTheta), 5.0);
}

float SampleSunShadowMap(float3 wpos, float3 n, float3 sunL)
{
    float dist = g_Eye.w > 0.5 ? length(wpos - g_Eye.xyz) : length(wpos);
    int   c    = dist < g_SmSplits.x ? 0 : (dist < g_SmSplits.y ? 1 : 2);
    float texelW = (c == 0) ? g_SmTexelWorld.x : ((c == 1) ? g_SmTexelWorld.y : g_SmTexelWorld.z);
    float3 p   = wpos + n * (texelW * 1.5 * g_SmInfo.z);
    float4 lp  = mul(float4(p, 1.0), g_SmLightVP[c]);
    float3 ndc = lp.xyz / max(lp.w, 1e-6);
    float2 uv  = float2(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5);
    if (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0 || ndc.z <= 0.0 || ndc.z >= 1.0)
        return 1.0;

    float ndl    = saturate(dot(n, sunL));
    float cmpZ   = ndc.z - (0.0004 + 0.0014 * (1.0 - ndl)) * g_SmInfo.z;
    float radius = g_SmSplits.w * (0.5 + 2.5 * g_SmInfo.w);

    static const float2 kPcf[9] = {
        float2(-1.0, -1.0), float2(0.0, -1.0), float2(1.0, -1.0),
        float2(-1.0,  0.0), float2(0.0,  0.0), float2(1.0,  0.0),
        float2(-1.0,  1.0), float2(0.0,  1.0), float2(1.0,  1.0)
    };
    float sum = 0.0;
    [unroll]
    for (int t = 0; t < 9; ++t)
        sum += g_SunShadowMap.SampleCmpLevelZero(g_SunShadowSampler, float3(uv + kPcf[t] * radius, (float)c), cmpZ);
    return sum / 9.0;
}
)";

// Texture sampling of the imported model parts (base colour + the alpha of cut out materials). Its own literal: the depth only prepass shader (kMeshDepthPS) shares it, so the prepass
// alpha test is exactly the full shader's. (MSVC allows at most ~16380 characters per string literal, so the pixel shader is several literals joined where the source is built: join this one before kMeshPS2.)
inline constexpr const char* kMeshSampleBase = R"(
#ifdef MODEL
// Imported glTF model part: base colour texture (a 1x1 white one when the material has none).
// MeshConstants.g_WarpOn (a model is never corner-pinned through x here, y/z/w are free): y = 1 -> alpha cut out below z, y = 2 -> alpha blended, w = the material's base alpha factor.
Texture2D    g_BaseTex;
SamplerState g_BaseSampler;

// Texture filtering of the model, chosen per draw (g_Warp[0].w, unused by models otherwise; the sampler itself stays trilinear / wrap):
//   0 smooth    : the sampler as is (bilinear when magnified, trilinear when shrunk)
//   1 pixelated : NEAREST when magnified (each texel stays a sharp square, what a 16x16 pixel art texture wants), still mip filtered when shrunk so it does not shimmer
//   2 nearest   : like pixelated, but with plain nearest texel, no mips at all (hard, shimmers at a distance)
// One texture read of the given filter mode. lodScale widens the gradients (1 = the mip the hardware would pick); mipped: nearest mode follows the mips too.
float4 SampleBaseLod(float2 uv, float2 dx, float2 dy, float2 size, int mode, float footprint, float lodScale, float snapFrom, bool mipped)
{
    float2 sdx = dx * lodScale;
    float2 sdy = dy * lodScale;

    if (mode <= 0)
        return g_BaseTex.SampleGrad(g_BaseSampler, uv, sdx, sdy);

    if (mode == 1 || mipped)
    {
        // Sampling exactly at a texel centre makes the bilinear filter return that texel alone; the gradients pick the mip level.
        // That only makes sense while a texel is at least a pixel big. Once texels get smaller than a pixel (far away) the snap moves the sample in jumps of
        // one base texel inside a much coarser mip, so distant terrain crawls like noise when the camera moves. The snap therefore fades out between
        // snapFrom and snapFrom + 1 texels per pixel, and the far view is plain trilinear / anisotropic.
        float2 snapped = (floor(uv * size) + 0.5) / size;
        float2 at      = lerp(snapped, uv, smoothstep(snapFrom, snapFrom + 1.0, footprint));
        return g_BaseTex.SampleGrad(g_BaseSampler, at, sdx, sdy);
    }

    int2 dim = int2(size);
    int2 c   = int2(floor(uv * size));
    c = ((c % dim) + dim) % dim; // wrap (the model sampler repeats)
    return g_BaseTex.Load(int3(c, 0));
}

float4 SampleBase(float2 uv)
{
    // Derivatives first, outside any branch (an explicit gradient sample is the same as Sample, and never sits in divergent flow control)
    float2 dx = ddx(uv);
    float2 dy = ddy(uv);

    int mode = (int)(g_Warp[0].w + 0.5);

    float w, h;
    g_BaseTex.GetDimensions(w, h);
    float2 size = float2(w, h);

    float footprint = max(length(dx * size), length(dy * size)); // texels covered by one pixel

    float4 res = SampleBaseLod(uv, dx, dy, size, mode, footprint, 1.0, 0.75, false);

    // Cut out (MASK) and see-through (BLEND) materials: the alpha gets a mild far push of one mip level so the shapes of leaves, grass sprites and glass keep their outline.
    if (g_WarpOn.y > 0.5)
    {
        float lodAlpha = lerp(1.0, 2.0, smoothstep(1.0, 3.0, footprint));
        res.a = SampleBaseLod(uv, dx, dy, size, mode, footprint, lodAlpha, 0.75, false).a;
    }

    return res;
}
#endif

)";

// Second half of the mesh pixel shader: the vertex to pixel struct and main. Needs kMeshSampleBase in front of it.
inline constexpr const char* kMeshPS2 = R"(
struct PSIn
{
    float4 Clip : SV_POSITION;
    float3 WPos : TEXCOORD0;
    float3 WNrm : TEXCOORD1;
    float2 UV   : TEXCOORD2;
};

float4 main(in PSIn i) : SV_TARGET
{
    float3 n      = normalize(i.WNrm);
    float3 albedo = g_Color.rgb;
    float  alpha  = g_Color.a;

    // How the world position changes across the screen (derivatives: outside every branch and loop): the size of one pixel on the surface, for the ray's start offset.
    float3 wdx  = ddx(i.WPos);
    float3 wdy  = ddy(i.WPos);

#ifdef MODEL
    float4 tex = SampleBase(i.UV);
    albedo *= tex.rgb;
    if (g_WarpOn.y > 1.5)
    {
        // BLEND material (water, glass): the texture's alpha and the material's base alpha make the surface see-through. The pipeline blends it over what
        // is already drawn (depth tested, depth not written), the host draws these after the opaque parts, farthest first.
        alpha *= tex.a * g_WarpOn.w;
        clip(alpha - 0.004);
    }
    else if (g_WarpOn.y > 0.5)
        clip(tex.a * g_WarpOn.w - g_WarpOn.z); // MASK materials are cut out
#endif

    // Depth pre pass (g_Flags.y): only the alpha test above matters, the pixel is drawn again later with the full shader. With the depth already there, that later draw
    // only runs the (expensive: ray queries) rest of this shader for the VISIBLE fragment of each pixel instead of for every overlapping leaf card.
    if (g_Flags.y > 0.5)
        return float4(0.0, 0.0, 0.0, 1.0);

    // Unlit (a skybox, an emissive backdrop): the albedo / texture is the final colour. No lights, no ambient, no shadows, no debug checker / edge lines.
    if (g_Flags.x > 0.5)
        return float4(saturate(albedo), alpha);

    if (g_Params.x > 0.5) // checker (the sphere): makes its rotation visible
    {
        float2 g    = i.UV * float2(12.0, 6.0);
        float  dark = fmod(floor(g.x) + floor(g.y), 2.0);
        albedo *= lerp(1.0, 0.84, dark);
    }
    if (g_Params.y > 0.5) // dark line along the border of every face (the cube)
    {
        float e = min(min(i.UV.x, 1.0 - i.UV.x), min(i.UV.y, 1.0 - i.UV.y));
        albedo *= lerp(0.55, 1.0, smoothstep(0.012, 0.03, e));
    }

    float3 v = g_Eye.w > 0.5 ? normalize(g_Eye.xyz - i.WPos) : float3(0.0, 0.0, 1.0);
#ifdef MODEL
    if (dot(n, v) < 0.0) // two sided: an open surface seen from behind is lit like its front
        n = -n;
#endif

    bool  pbrOn = g_Pbr.x > 0.5;
    float3 pbrAlbedo = albedo;
    float  pbrMetallic = 0.0;
    float  pbrRoughness = 0.5;
    float  pbrAo = 1.0;
    float3 pbrEmissive = float3(0.0, 0.0, 0.0);
    int    pbrMask = (int)(g_PbrMaps.w + 0.5);
    if (pbrOn)
    {
        float2 puv = i.UV * max(g_PbrColor.w, 0.001);
        float4 pbrAlbedoSample = g_PbrMaps.x > 0.5 ? g_PbrAlbedo.Sample(g_PbrSampler, puv) : float4(1.0, 1.0, 1.0, 1.0);
        pbrAlbedo = g_PbrMaps.x > 0.5 ? pbrAlbedoSample.rgb : g_PbrColor.rgb;
        if (g_PbrMaps.x > 0.5)
            alpha *= pbrAlbedoSample.a;
        if ((pbrMask & 8) != 0)
            alpha *= g_PbrOpacityTex.Sample(g_PbrSampler, puv).r;
        alpha *= saturate(g_PbrExtra.x);
        if (alpha < 0.002)
            discard;
#ifdef MODEL
        if (g_PbrMaps.x <= 0.5)
            pbrAlbedo *= albedo;
#endif
        pbrMetallic = saturate(g_Pbr.y * (g_PbrMaps.y > 0.5 ? g_PbrMetallic.Sample(g_PbrSampler, puv).r : 1.0));
        pbrRoughness = clamp(g_Pbr.z * (g_PbrMaps.z > 0.5 ? g_PbrRoughness.Sample(g_PbrSampler, puv).r : 1.0), 0.04, 1.0);
        if ((pbrMask & 1) != 0)
            n = PbrPerturbNormal(n, i.WPos - (g_Eye.w > 0.5 ? g_Eye.xyz : float3(0.0, 0.0, 1.0)), puv, g_PbrNormal.Sample(g_PbrSampler, puv).xyz, g_Pbr.w);
        if ((pbrMask & 2) != 0)
            pbrAo = lerp(1.0, g_PbrAo.Sample(g_PbrSampler, puv).r, saturate(g_PbrEmissive.w));
        pbrEmissive = g_PbrEmissive.rgb * ((pbrMask & 4) != 0 ? g_PbrEmissiveTex.Sample(g_PbrSampler, puv).rgb : float3(1.0, 1.0, 1.0));
    }
    float3 pbrF0 = lerp(float3(0.04, 0.04, 0.04), pbrAlbedo, pbrMetallic);
    float  pbrA = pbrRoughness * pbrRoughness;
    float  pbrA2 = pbrA * pbrA;
    float  pbrK = (pbrRoughness + 1.0);
    pbrK = (pbrK * pbrK) * 0.125;
    float  pbrNdv = max(dot(n, v), 0.001);
    float3 pbrLo = float3(0.0, 0.0, 0.0);

    float3 diffuse = float3(0.0, 0.0, 0.0);
    float3 spec    = float3(0.0, 0.0, 0.0);
#ifdef RT_DEBUG
    float  rtVis   = -1.0; // debug view: the ray traced sun visibility of this pixel (-1 = the sun is not traced here)
#endif
    int    count   = (int)g_LightCount.x;
#ifdef RT_SHADOWS
    // Hoist shadow mask reads and inline RayQuery outside the per-light loop so g_RtMask is loaded at most once per pixel
    // and the RayQuery state machine is not instantiated inside the loop body.
    float4 rtMask0 = float4(1.0, 1.0, 1.0, 1.0);
    float4 rtMask1 = float4(1.0, 1.0, 1.0, 1.0);
    if (g_Flags.z > 0.5)
    {
        int2 mpx = int2(i.Clip.xy);
        rtMask0 = g_RtMask.Load(int4(mpx, 0, 0));
        if (asuint(g_RtBulbInfo.y) != 0u)
            rtMask1 = g_RtMask.Load(int4(mpx, 1, 0));
    }
    float  sunVis  = 1.0;
    int    sunIdx  = (int)g_RtInfo.x;
    if (sunIdx >= 0 && sunIdx < count && g_LightVec[sunIdx].w <= 0.5)
    {
        float3 sunL = normalize(g_LightVec[sunIdx].xyz);
        if (g_Flags.z > 0.5)
        {
            if (dot(n, sunL) > 0.0)
            {
                sunVis = rtMask0.x;
#ifdef RT_DEBUG
                rtVis = sunVis;
#endif
            }
        }
        else
        {
            sunVis = RtSunVisibility(i.WPos, n, sunL, i.Clip.xy, max(length(wdx), length(wdy)));
#ifdef RT_DEBUG
            if (dot(n, sunL) > 0.0)
                rtVis = sunVis;
#endif
        }
    }
#endif
    for (int k = 0; k < count; ++k)
    {
        float3 l   = g_LightVec[k].xyz;
        float  att = 1.0;
        if (g_LightVec[k].w > 0.5) // point light
        {
            float3 d    = l - i.WPos;
            float  dist = length(d);
            l   = d / max(dist, 1e-4);
            // Smooth window over the Range: full strength at the bulb, exactly 0 at Range, zero slope at both ends. The distance is measured in
            // fractions of the Range, so the bright core (hot spot) and the edge of the light both scale with the Range slider. (The old
            // (1 - d / Range)^2 dropped steeply right next to the bulb and was almost flat far out, so with a big Range the spot was set by the
            // surface angle alone and the Range seemed to do nothing.)
            float t = saturate(dist / max(g_LightColor[k].w, 1e-4));
            att = 1.0 - t * t;
            att *= att;
        }
        else
        {
            l = normalize(l);
        }

#ifdef RT_SHADOWS
        // The ray traced sun (RtInfo.x = its index): uses the hoisted sunVis
        if (k == sunIdx && att > 0.0 && dot(n, l) > 0.0)
        {
            att *= lerp(1.0, sunVis, g_RtInfo.w);
        }
        // A ray traced bulb: visibility comes from the hoisted shadow mask registers (rtMask0 / rtMask1)
        if (g_Flags.z > 0.5 && g_LightVec[k].w > 0.5 && RtBulbTraced(k) && att > 0.0 && dot(n, l) > 0.0)
        {
            float bv = RtBulbMaskCached(RtBulbSlot(k), rtMask0, rtMask1);
            att *= lerp(1.0, bv, g_RtBulbInfo.w);
        }
#endif
        int smSunIdx = (int)floor(g_SmInfo.x + 0.5);
        if (g_SmInfo.x >= -0.5 && k == smSunIdx && att > 0.0 && dot(n, l) > 0.0)
        {
            float smVis = SampleSunShadowMap(i.WPos, n, l);
            att *= lerp(1.0, smVis, g_SmInfo.y);
        }
        float ndl = saturate(dot(n, l));
        float3 h  = normalize(l + v);
        if (pbrOn)
        {
            if (ndl > 0.0)
            {
                float ndh = saturate(dot(n, h));
                float hdv = saturate(dot(h, v));
                float D = PbrD_GGX(ndh, pbrA2);
                float G = PbrG_SchlickGGX(pbrNdv, pbrK) * PbrG_SchlickGGX(ndl, pbrK);
                float3 F = PbrF_Schlick(hdv, pbrF0);
                float3 kD = (1.0 - F) * (1.0 - pbrMetallic);
                float3 specBrdf = (D * G * F) / max(4.0 * pbrNdv * ndl, 0.001);
                pbrLo += (kD * pbrAlbedo / 3.14159265 + specBrdf) * g_LightColor[k].rgb * (ndl * att);
            }
        }
        else
        {
            diffuse += g_LightColor[k].rgb * (ndl * att);
            if (ndl > 0.0)
                spec += g_LightColor[k].rgb * (pow(saturate(dot(n, h)), g_Params.w) * g_Params.z * att * g_Fidelity.x);
        }
    }

    float3 color;
    if (pbrOn)
    {
        float3 R = reflect(-v, n);
        float3 F_ibl = PbrF_SchlickRoughness(pbrNdv, pbrF0, pbrRoughness);
        float3 kD_ibl = (1.0 - F_ibl) * (1.0 - pbrMetallic);
        float  hemi = saturate(R.y * 0.5 + 0.5);
        float3 skyTop = max(g_Ambient.rgb * 1.6, float3(0.36, 0.48, 0.68));
        float3 skyGround = max(g_Ambient.rgb * 0.55, float3(0.11, 0.12, 0.15));
        float3 envSpec = lerp(skyGround, skyTop, hemi) * lerp(1.0, 0.25, pbrRoughness * pbrRoughness);
        if (count > 0 && g_LightVec[0].w <= 0.5)
        {
            float3 sDir = normalize(g_LightVec[0].xyz);
            float  sSpot = pow(saturate(dot(R, sDir)), lerp(64.0, 2.0, pbrRoughness));
            envSpec += g_LightColor[0].rgb * sSpot * lerp(0.55, 0.06, pbrRoughness);
        }
        float3 pbrAmb = (kD_ibl * pbrAlbedo * g_Ambient.rgb * 1.35 + F_ibl * envSpec) * pbrAo;
        color = pbrAmb + pbrLo + pbrEmissive;
        color = color / (1.0 + color * 0.35);
        color = pow(saturate(color), 1.0 / 2.2);
    }
    else
    {
        color = albedo * (g_Ambient.rgb + diffuse) + spec;
    }
#ifdef RT_DEBUG
    // Debug view (SPARKYEDIT_RT_DEBUG=1): green = a ray reaches the sun, red = something blocks it, blue = the sun is not traced here (facing away / not the ray traced light)
    return float4(rtVis < 0.0 ? float3(0.0, 0.0, 0.6) : float3(1.0 - rtVis, rtVis, 0.0), 1.0);
#endif
    return float4(saturate(color), alpha);
}
)";


// The depth only prepass shader of cut out model parts (leaves, grass, fences). Opaque parts need no pixel shader at all; only these do. The alpha test is the same code as the
// full shader's (kMeshSampleBase + the same clips, in the same order), so the prepass writes depth exactly where the colour pass later draws. No lights, no ray queries: it runs
// at full occupancy instead of with the register footprint of the ray query shader. Build it with #define MODEL 1 in front of kMeshCommon.
inline constexpr const char* kMeshDepthPS = R"(
struct PSIn
{
    float4 Clip : SV_POSITION;
#ifndef DEPTH_LITE // DEPTH_LITE: the input of kMeshDepthCutoutVS (clip position + uv only), the full colour vertex shader outputs the other two as well
    float3 WPos : TEXCOORD0;
    float3 WNrm : TEXCOORD1;
#endif
    float2 UV   : TEXCOORD2;
};

float4 main(in PSIn i) : SV_TARGET
{
#ifdef MODEL
    float4 tex   = SampleBase(i.UV);
    float  alpha = g_Color.a;
    if (g_WarpOn.y > 1.5)
    {
        alpha *= tex.a * g_WarpOn.w;
        clip(alpha - 0.004);
    }
    else if (g_WarpOn.y > 0.5)
        clip(tex.a * g_WarpOn.w - g_WarpOn.z);
#endif
    return float4(0.0, 0.0, 0.0, 0.0); // the colour target is write masked off in this pipeline: only the depth (and the clip) matters
}
)";

// ---- depth only vertex shaders of the pre pass (SPARKYEDIT_RT_DEPTHVS, see RendererContext.h) ----
// They compute exactly the clip position kMeshVS computes (same corner pin maths, the same two matrix products, `precise` in both) and nothing else: no normal, no world position.
// Build with kMeshCommon in front. Opaque parts read a position only vertex buffer (ATTRIB0 only); cut out parts also read the uv (ATTRIB2) for the alpha test.
// The corner pin block below is a copy of kMeshVS's, position part only: keep the two in step.
inline constexpr const char* kMeshDepthPosCommon = R"(
float3 DepthPos(float3 ip)
{
    precise float3 pos = ip;
    if (g_WarpOn.x > 0.5)
    {
        float a = ip.x + 0.5;
        float b = 0.5 - ip.y;
        float c = ip.z + 0.5;
        float ia = 1.0 - a, ib = 1.0 - b, ic = 1.0 - c;

        float3 f00 = g_Warp[0].xyz, f10 = g_Warp[1].xyz, f11 = g_Warp[2].xyz, f01 = g_Warp[3].xyz;
        float3 k00 = g_Warp[4].xyz, k10 = g_Warp[5].xyz, k11 = g_Warp[6].xyz, k01 = g_Warp[7].xyz;

        float3 front = ia * ib * f00 + a * ib * f10 + a * b * f11 + ia * b * f01;
        float3 back  = ia * ib * k00 + a * ib * k10 + a * b * k11 + ia * b * k01;
        pos = lerp(back, front, c);
    }
    return pos;
}
)";

inline constexpr const char* kMeshDepthVS = R"(
struct VSIn
{
    float3 Pos : ATTRIB0;
};

struct VSOut
{
    float4 Clip  : SV_POSITION;
    float4 CropD : SV_ClipDistance0;
};

void main(in VSIn i, out VSOut o)
{
    precise float3 pos = DepthPos(i.Pos);
    precise float4 wp  = mul(float4(pos, 1.0), g_World);
    precise float4 clipPos = mul(wp, g_Camera);
    o.Clip  = clipPos;
    o.CropD = CropDistances(i.Pos);
}
)";

inline constexpr const char* kMeshDepthCutoutVS = R"(
struct VSIn
{
    float3 Pos : ATTRIB0;
    float2 UV  : ATTRIB2;
};

struct VSOut
{
    float4 Clip  : SV_POSITION;
    float2 UV    : TEXCOORD2;
    float4 CropD : SV_ClipDistance0;
};

void main(in VSIn i, out VSOut o)
{
    precise float3 pos = DepthPos(i.Pos);
    precise float4 wp  = mul(float4(pos, 1.0), g_World);
    precise float4 clipPos = mul(wp, g_Camera);
    o.UV    = i.UV;
    o.Clip  = clipPos;
    o.CropD = CropDistances(i.Pos);
}
)";
