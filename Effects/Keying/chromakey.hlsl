// sparky:cuts    <- marker: this effect turns parts of the picture transparent; on a 3D object its depth must not stay in the scene where the picture was cut away (see isoOwnDepthWanted in Native/SceneRenderer/Frame/RenderCanvas.cpp)
// Chroma Key: removes a background of one colour (a green or blue screen) and makes it transparent, so the clips on the tracks below show through.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.
//
// values = Key Color (linear RGBA as the picker stores it, alpha unused); values2: x Similarity (%), y Smoothness (%), z Spill Suppression (%), w Edge Shrink (% of the picture height);
// values3: x Edge Feather (% of the picture height), y Show Matte (0 / 1), z / w the PAINTED model (hidden, written by the Paint Background / Paint Subject brushes: luma range, colour range; 0 = off).
//
// PAINTED mode (values3.z > 0): the brushes learned what the background looks like from the pixels that were painted over: the Key Color is its average, values3.z / values3.w how far its
// BRIGHTNESS and its COLOUR (chroma per unit of brightness) usually stray from that average. A pixel's distance is measured in those units (about 1 = a typical background pixel), and
// Similarity / Smoothness are then read in units of 6 of them (Similarity 100 % = 6 units). Because the brightness counts, a subject of the same hue as the screen but darker or brighter
// (an olive jumpsuit on an olive wall) is kept, which the plain colour key below cannot do. The subject brush only decides where Similarity and Smoothness are put.
//
// How it keys: the picture is judged by its CHROMA (the Cb / Cr part of YCbCr) relative to its own brightness, like an HSV saturation, so a screen that is lit unevenly (falloff, folds,
// shadows) is still one colour to the keyer. The distance of a pixel to the key is measured in units of the key's own saturation: 0 = the key itself, about 1 = a neutral grey (so skin,
// black and white are far away). A pixel that is MORE saturated than the key in the key's direction counts as the key (a more vivid screen is still removed); a pixel that is less
// saturated falls off smoothly. Similarity is the distance that becomes fully transparent, Smoothness the width of the fade after it.
//
// Spill suppression takes the key's colour out of what stays (the green glow on hair, shoulders and edges), keeping each pixel's brightness. It works harder where the matte is soft,
// and only on colours whose hue is close to the key's (within about 25 degrees fully, none beyond about 65), so a yellow or orange subject is not turned towards red.
// Edge Shrink / Edge Feather smooth and pull in the matte with one disc of taps. The taps read its input picture (Fetch): the host gives Chroma Key a pass of its own, so a colour effect
// placed before it in the chain is seen by the taps as well as by the pixel itself.

// The picker stores linear light but the picture holds display (gamma) values (the renderer does not convert): the key colour goes the same way back as the picker's swatch.
float3 KeyToDisplay(float3 lin)
{
    float3 c = saturate(lin);
    float3 hi = 1.055 * pow(max(c, 0.0001), 1.0 / 2.4) - 0.055;
    return lerp(hi, c * 12.92, step(c, 0.0031308));
}

// BT.601 Cb and Cr of a display colour, each in -0.5 .. 0.5 (used for the spill, where the real amount of chroma is what is taken out)
float2 KeyChroma(float3 c)
{
    return float2(dot(c, float3(-0.168736, -0.331264, 0.5)), dot(c, float3(0.5, -0.418688, -0.081312)));
}

// The same chroma per unit of brightness (the largest channel; the 0.04 keeps noise in near black from being blown up): a screen in shadow keeps its value.
float2 KeyVivid(float3 c)
{
    return KeyChroma(c) / (max(c.r, max(c.g, c.b)) + 0.04);
}

// Distance of a colour to the key in units of the key's saturation (keyCC = the key's vivid chroma, keySat = its length, never 0).
float KeyDistance(float3 c, float2 keyCC, float keySat)
{
    float2 dir = keyCC / keySat;                     // the key's hue as a unit vector
    float2 cc = KeyVivid(c);
    float along = dot(cc, dir);                      // how much of the key's chroma the pixel has
    float2 across = cc - dir * along;                // what it has of any other hue
    float lack = max(keySat - along, 0.0);           // missing key chroma (more than the key is not a lack)
    return sqrt(lack * lack + dot(across, across)) / keySat;
}

// 0 = the screen (transparent), 1 = foreground (opaque)
float KeyMatte(float3 c, float2 keyCC, float keySat, float tol, float soft, float keyY, float2 paint)
{
    if (paint.x > 0.0)
    {
        float dy = (dot(c, float3(0.299, 0.587, 0.114)) - keyY) / paint.x;
        float dc = length(KeyVivid(c) - keyCC) / max(paint.y, 0.005);
        float d = sqrt((dy * dy) + (dc * dc));
        return smoothstep(tol * 6.0, (tol + soft) * 6.0, d);
    }
    return smoothstep(tol, tol + soft, KeyDistance(c, keyCC, keySat));
}

float4 Effect(EffectInput e)
{
    float3 key = KeyToDisplay(e.values.rgb);
    float2 keyCC = KeyVivid(key);
    float keyY = dot(key, float3(0.299, 0.587, 0.114));
    float2 paint = float2(max(e.values3.z, 0.0), max(e.values3.w, 0.0));   // the painted model: 0 = the plain colour key
    float keySat = max(length(keyCC), 0.02);         // a grey key has no hue to look for: keep the maths finite
    float2 dir = normalize(KeyChroma(key) + float2(0.000001, 0.0));   // the key's hue for the spill (the same direction as keyCC, from the plain chroma)

    float tol = saturate(e.values2.x / 100.0);
    float soft = max(e.values2.y / 100.0, 0.001);
    float spill = saturate(e.values2.z / 100.0);
    float shrink = e.values2.w / 100.0;              // picture heights
    float feather = e.values3.x / 100.0;
    float px = max(fwidth(e.uv.y), 0.0001);          // one pixel in picture heights (taken outside any branch: it needs the neighbouring pixels)

    float3 c = e.color.rgb;
    float a = KeyMatte(c, keyCC, keySat, tol, soft, keyY, paint);

    // Edge Shrink / Feather: the mean of the matte over a disc, then a threshold. On a straight edge the mean ramps from 0 to 1 across the disc; the threshold shrink / R picks the
    // part of the ramp that starts `shrink` inside the old edge and is `w` wide, so shrink = 0 is a plain blur of the matte and a small w is a hard cut `shrink` further in.
    if (shrink > 0.00001 || feather > 0.00001)
    {
        float w = max(feather, px);                  // the new edge is never harder than a pixel
        float R = max(shrink, 0.0) + 0.5 * w;
        float sum = a;
        for (int k = 0; k < 24; k++)
        {
            float t = (k + 0.5) / 24.0;
            float ang = k * 2.39996323;              // golden angle: an even spread over the disc
            float2 o = float2(cos(ang), sin(ang)) * sqrt(t) * R;
            o.x /= e.aspect;                         // R is in picture heights: in uv-x that is 1 / aspect as much
            sum += KeyMatte(Fetch(saturate(e.uv + o)).rgb, keyCC, keySat, tol, soft, keyY, paint);
        }
        float lo = max(shrink, 0.0) / R;
        a = saturate((sum / 25.0 - lo) / max(1.0 - lo, 0.0001));
    }

    if (e.values3.y > 0.5)
        return float4(a, a, a, 1.0);                 // the matte itself: white stays, black goes

    // Spill: take the key's chroma out of the pixel, keep its luma. Stronger where the matte is soft, because those pixels are part screen by definition.
    float amt = saturate(spill * (1.0 + (1.0 - a)));
    float y = dot(c, float3(0.299, 0.587, 0.114));
    float2 cc = KeyChroma(c);
    float along = dot(cc, dir);
    float hue = smoothstep(0.42, 0.91, along / max(length(cc), 0.0001));   // cosine of the angle to the key's hue: 1 within ~25 degrees, 0 beyond ~65
    cc -= dir * max(along, 0.0) * amt * hue;
    float3 rgb = float3(y + 1.402 * cc.y, y - 0.344136 * cc.x - 0.714136 * cc.y, y + 1.772 * cc.x);

    return float4(saturate(rgb), e.color.a * a);
}
