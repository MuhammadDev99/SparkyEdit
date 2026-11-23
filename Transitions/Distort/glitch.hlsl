// Glitch transition. Runs once per pixel for EACH clip of the cut (see kPSTransitionHead in Native/SceneRenderer/Shaders/LayerShaders.h):
//   t.incoming = 0  the clip that is leaving     t.incoming = 1  the clip that is arriving (drawn over the leaving one)
// Both clips run the same maths on the same random pattern (t.seed + the stepped time), so the glitch lines up across the cut.
// Geometry is measured on the CANVAS (t.screen), not on the clip's own picture, so two clips of different size or position are cut by the same edge.
// Parameters (see glitch.sptrans): t.values.x intensity, .y number of slices, .z RGB split, .w block size.

float Hash21(float2 p)
{
    float3 q = frac(float3(p.xyx) * 0.1031);
    q += dot(q, q.yzx + 33.33);
    return frac((q.x + q.y) * q.z);
}

float4 Transition(TransitionInput t)
{
    float p = saturate(t.progress);

    // How wild the glitch is: nothing at the ends, strongest in the middle
    float bell = sin(p * 3.14159265);
    float amount = saturate(t.values.x) * bell;

    // Stepped time: the pattern changes ~20 times over the transition, whatever the frame rate
    float tick = floor(p * 20.0) + floor(t.seed * 97.0);

    // 1. Slices: some horizontal bands slide sideways
    float slices = max(2.0, t.values.y);
    float row = floor(t.screen.y * slices);
    float rowRand = Hash21(float2(row, tick));
    float moves = step(0.55, Hash21(float2(row + 31.0, tick + 7.0)));   // roughly 45% of the bands move
    float shift = (rowRand - 0.5) * 2.0 * amount * 0.3 * moves;
    float2 sp = float2(t.screen.x + shift, t.screen.y);   // canvas position the band is taken from

    // 2. RGB split: the red and blue channels are sampled apart, more on the bands that move
    float split = t.values.z * amount * (0.4 + 1.2 * moves);
    float4 r = Fetch(ScreenToUv(t, sp + float2(split, 0.0)));
    float4 g = Fetch(ScreenToUv(t, sp));
    float4 b = Fetch(ScreenToUv(t, sp - float2(split, 0.0)));
    float4 c = float4(r.r, g.g, b.b, g.a);

    // 3. Blocks: every block of the picture has its own moment (0..1) when the incoming clip takes over.
    //    A block shows the incoming clip once the transition is past its moment. The blocks are square on screen (aspect corrected).
    float blockSize = max(2.0, t.values.w);
    float2 cell = floor(t.screen * float2(blockSize * t.screenAspect, blockSize));
    float moment = Hash21(cell + float2(t.seed * 13.0, 5.0));
    float showsIncoming = step(moment, p);

    // The block that is just switching flashes in a loud colour
    float edge = 1.0 - smoothstep(0.0, 0.06, abs(moment - p));
    float3 flash = c.rgb.gbr * float3(1.5, 0.35, 1.7) + 0.15;
    c.rgb = lerp(c.rgb, flash, saturate(edge * amount * 1.6));

    // Scanline flicker over the whole picture while it glitches
    float scan = 1.0 - 0.18 * amount * step(0.5, frac(t.screen.y * slices * 2.0 + tick * 0.37));
    c.rgb *= scan;

    // Which clip is visible in this block. The leaving clip stays solid when the arriving one is drawn over it (partner = 1): the arriving
    // clip alone cuts the blocks out. A clip without a partner (a transition on the start or the end of one clip) glitches in / out over what is below.
    float leavingVisible = t.partner > 0.5 ? lerp(1.0 - showsIncoming, 1.0, t.cover) : 1.0 - showsIncoming;
    float visible = t.incoming > 0.5 ? showsIncoming : leavingVisible;
    c.a *= visible;
    return c;
}
