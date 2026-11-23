// Relight: a light you can move across the picture, shading it with the surface normals made from the clip's depth (a face turns toward the light, a wall behind it stays darker).
// sparky:depth   <- marker: the host decodes the clip's depth (Depth panel); FetchDepth / DepthNormal / HasDepth come from kPSAuxDecl in Native/SceneRenderer/Shaders/LayerShaders.h
// sparky:pointwise
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, e.values = the params below in order.
//
// values : xyzw Light colour (rgb + unused alpha)
// values2: xy Light position (picture units 0..1, y down)   z Intensity (%)   w Ambient (%)
// values3: x Relief (%: how far the nearest point stands out of the picture, in picture heights)   y Height (% of the picture height: the light's distance from the picture)   z Wrap (%: soft terminator)   w Smooth (how wide the depth is averaged before the light reads it: hides 8 bit steps and codec blocks, 1..16)
//
// Without depth the picture is returned unchanged.

float4 Effect(EffectInput e)
{
    if (HasDepth() < 0.5)
        return e.color;

    float2 lightUv  = e.values2.xy;
    float3 lightCol = e.values.rgb;
    float intensity = e.values2.z / 100.0;
    float ambient   = e.values2.w / 100.0;
    float relief    = max(e.values3.x / 100.0, 0.01);
    float height    = max(e.values3.y / 100.0, 0.02);
    float wrap      = saturate(e.values3.z / 100.0);
    float softR   = clamp(e.values3.w, 1.0, 16.0);

    float3 n = DepthNormal(e.uv, relief, softR);
    // positions in picture heights: x spans the aspect, the surface stands (1 - depth) * relief toward the viewer
    float3 p = float3((e.uv - 0.5) * float2(e.aspect, 1.0), (1.0 - FetchDepth(e.uv)) * relief);
    float3 l = float3((lightUv - 0.5) * float2(e.aspect, 1.0), height);
    float3 toL = l - p;
    toL.y = -toL.y;                                                       // the normal's y is UP, uv's y is down
    float  dist2 = dot(toL, toL);
    float3 dir = toL * rsqrt(max(dist2, 1e-6));

    float ndl   = dot(n, dir);
    float lit   = saturate((ndl + wrap) / (1.0 + wrap));                  // wrapped diffuse: soft terminator
    float atten = 1.0 / (1.0 + 2.5 * dist2);
    float3 light = ambient + intensity * lit * atten * 2.0 * lightCol;
    return float4(e.color.rgb * light, e.color.a);
}
