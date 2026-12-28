#version 450
#extension GL_EXT_samplerless_texture_functions : require

layout(location = 0) in vec2 f_localCoord;
layout(location = 1) in vec2 f_size;
layout(location = 2) in vec4 f_bodyColor;
layout(location = 3) in vec4 f_headerColor;
layout(location = 4) in vec4 f_itemState;
layout(location = 5) in vec4 f_display;
layout(location = 6) in vec4 f_media;

layout(set = 0, binding = 0) uniform Uniforms {
    vec2 u_resolution;
    float u_scrollOffset;
    float u_zoom;
    float u_totalPeaks;
    float u_peaksTexWidth;
    float u_peaksTexHeight;
    float u_dpiScale;
};

layout(set = 0, binding = 1) uniform texture2DArray CatTex;
layout(set = 0, binding = 2) uniform texture2D PeaksTex;
layout(set = 0, binding = 3) uniform texture2D AtlasTex;
layout(set = 0, binding = 4) uniform sampler LinearSamp;
layout(set = 0, binding = 5) uniform sampler PointSamp;

layout(location = 0) out vec4 out_color;

float BoxSDF(vec2 p, vec2 b, float r) {
    vec2 q = abs(p) - b + r;
    return min(max(q.x, q.y), 0.0) + length(max(q, 0.0)) - r;
}

// Locked-track hatch: fine 45 degree anti-aliased lines in screen space. Lane and clips share this function
// (same period and phase), so the pattern runs unbroken from the empty lane across the clips on it.
float LockHatch() {
    float period = 7.0 * u_dpiScale;
    float width  = 1.0 * u_dpiScale;
    float d = mod(gl_FragCoord.x + gl_FragCoord.y, period);
    return clamp(width - d + 0.5, 0.0, 1.0);
}

float fetchAtlasA(ivec2 coord) {
    return texelFetch(sampler2D(AtlasTex, PointSamp), coord, 0).a;
}

// Ruler labels: appends the digits of v (no leading zeros, up to 3 digits) to chars, returns the new length
int RulerPushNum(inout int chars[16], int n, int v) {
    if (v >= 100) chars[n++] = (v / 100) % 10;
    if (v >= 10) chars[n++] = (v / 10) % 10;
    chars[n++] = v % 10;
    return n;
}

// Ruler label glyph advance (px): digits 7, ':' 5, 's' 6, 'f' 5 at 1.0 dpi
float RulerGlyphW(int g) {
    if (g == 10) return floor(5.0 * u_dpiScale);
    if (g == 11) return floor(6.0 * u_dpiScale);
    if (g == 12) return floor(5.0 * u_dpiScale);
    return floor(7.0 * u_dpiScale);
}

void main() {
    int itemType = int(f_itemState.z + 0.5);

    // 1. Playhead needle (ItemType 30)
    if (itemType == 30) {
        out_color = f_bodyColor; // playhead (cyan) and snap guide (amber) share this thin vertical line
        return;
    }

    // 2. Track / ruler divider line (ItemType 31)
    if (itemType == 31) {
        out_color = f_bodyColor;
        return;
    }

    // 3. Marquee selection box (ItemType 32)
    if (itemType == 32) {
        // Quad is pixel-snapped on the CPU, so fragment centres sit at k + 0.5 and "< borderPx" paints exactly
        // borderPx whole pixels on every side (the old "<= 1.0 * dpi" test flickered between 1 and 2 px).
        float borderPx = max(1.0, floor(u_dpiScale + 0.5));
        float bDist = min(min(f_localCoord.x, f_size.x - f_localCoord.x), min(f_localCoord.y, f_size.y - f_localCoord.y));
        if (bDist < borderPx) {
            out_color = vec4(0.22, 0.74, 0.97, 0.90);
        } else {
            out_color = vec4(0.15, 0.45, 0.85, 0.25);
        }
        return;
    }

    // 4. Track lane background (ItemType 33)
    if (itemType == 33) {
        bool isLocked = f_itemState.x > 0.5;
        bool isDimmed = f_itemState.y > 0.5;

        // The CPU sets f_headerColor.a = 1 on a light-theme lane (rgb = the sunk colour); 0 = the original dark look.
        bool lightLane = f_headerColor.a > 0.5;

        vec4 col = f_bodyColor;
        if (isDimmed) {
            col.rgb *= lightLane ? 0.78 : 0.35;
        }

        if (isLocked) {
            // Calm, neutral "inactive" lane: slightly sunk, with a faint hatch (light on dark lanes, dark on light lanes; no colour cast).
            col.rgb = mix(col.rgb, lightLane ? f_headerColor.rgb : vec3(0.055, 0.055, 0.068), 0.55);
            col.rgb += LockHatch() * (lightLane ? -0.06 : 0.05);
        }

        out_color = col;
        return;
    }

    // 5. Ruler lane background (ItemType 34)
    if (itemType == 34) {
        out_color = f_bodyColor;
        return;
    }

    // 6. Ruler tick line (ItemType 35)
    if (itemType == 35) {
        out_color = f_bodyColor;
        return;
    }

    // 7. Ruler timecode label (ItemType 36): only the units that are needed (see Timecode.FormatRuler, keep in step)
    //    under a minute "5s", under an hour "M:SS", from an hour "H:MM:SS"; a tick that is not on a whole second while the
    //    ruler is zoomed in below one second per tick gets the frame count appended ("5s:12f").
    if (itemType == 36) {
        int totalFrames = int(f_itemState.x + 0.5);
        int fps = int(f_itemState.y + 0.5);
        if (fps <= 0) fps = 30;
        int step = int(f_display.y + 0.5);

        int frame = totalFrames % fps;
        int totalSec = totalFrames / fps;
        int sec = totalSec % 60;
        int totalMin = totalSec / 60;
        int min = totalMin % 60;
        int hrs = totalMin / 60;

        // glyph codes: 0-9 digits, 10 ':', 11 's', 12 'f'
        int chars[16];
        int n = 0;
        if (hrs > 0) {
            n = RulerPushNum(chars, n, hrs);
            chars[n++] = 10;
            chars[n++] = min / 10;
            chars[n++] = min % 10;
            chars[n++] = 10;
            chars[n++] = sec / 10;
            chars[n++] = sec % 10;
        } else if (totalMin > 0) {
            n = RulerPushNum(chars, n, min);
            chars[n++] = 10;
            chars[n++] = sec / 10;
            chars[n++] = sec % 10;
        } else {
            n = RulerPushNum(chars, n, sec);
            chars[n++] = 11;
        }
        if (step > 0 && (step % fps) != 0 && frame != 0) {
            chars[n++] = 10;
            n = RulerPushNum(chars, n, frame);
            chars[n++] = 12;
        }

        float textW = 0.0;
        for (int c = 0; c < n; c++)
            textW += RulerGlyphW(chars[c]);

        // The frame-0 label is left-aligned next to its tick; every other label is centered on its tick
        bool leftAligned = f_itemState.w > 0.5;
        float startX = leftAligned ? 0.0 : floor((f_size.x - textW) * 0.5);

        float curX = f_localCoord.x - startX;
        int curPixelY = int(floor(f_localCoord.y));
        int rowH = int(floor(32.0 * u_dpiScale));
        int row20Y = 20 * rowH;

        float cursorX = 0.0;
        int glyphCode = -1;
        float glyphLocalX = 0.0;

        for (int c = 0; c < n; c++) {
            float w = RulerGlyphW(chars[c]);
            if (curX >= cursorX && curX < cursorX + w) {
                glyphCode = chars[c];
                glyphLocalX = curX - cursorX;
                break;
            }
            cursorX += w;
        }

        if (glyphCode >= 0) {
            int sampleX = 0;
            if (glyphCode == 10) {
                sampleX = int(floor(130.0 * u_dpiScale + glyphLocalX));
            } else if (glyphCode == 11) {
                sampleX = int(floor(136.0 * u_dpiScale + glyphLocalX));
            } else if (glyphCode == 12) {
                sampleX = int(floor(143.0 * u_dpiScale + glyphLocalX));
            } else {
                sampleX = int(floor(float(glyphCode) * floor(7.0 * u_dpiScale) + glyphLocalX));
            }
            int sampleY = row20Y + curPixelY;
            float textA = fetchAtlasA(ivec2(sampleX, sampleY));
            if (textA <= 0.05) discard;
            out_color = vec4(f_bodyColor.rgb, textA * 0.95);
        } else {
            discard;
        }
        return;
    }

    // 8. Playhead cap badge (ItemType 37)
    if (itemType == 37) {
        float midX = f_size.x * 0.5;
        float splitY = f_size.y * 0.50;
        float coverage = 1.0;

        if (f_localCoord.y > splitY) {
            // Anti-aliased taper: signed distance (px, inside = positive) to the slanted edge
            float taperH = max(1.0, f_size.y - splitY);
            float relY = f_localCoord.y - splitY;
            float edgeX = midX * (1.0 - relY / taperH);
            float dist = (edgeX - abs(f_localCoord.x - midX)) * inversesqrt(1.0 + (midX * midX) / (taperH * taperH));
            coverage = min(coverage, clamp(dist + 0.5, 0.0, 1.0));
            if (coverage <= 0.0) discard;
        }

        out_color = vec4(f_bodyColor.rgb, coverage); // follows the playhead colour (cyan, red while buzzing)
        return;
    }

    // 8b. Work-area In/Out flag (ItemType 39): a "[" (In) or "]" (Out) bracket. The vertical bar sits on the
    // outer edge (the frame itself); the serifs at top and bottom point into the work area. The bottom serif
    // is the same thickness as the CPU-drawn range strip (item 38) so bracket and strip join seamlessly.
    if (itemType == 39) {
        bool isOutFlag = f_itemState.w > 0.5;
        float needleW = max(1.0, floor(u_dpiScale + 0.5));
        float barW = max(needleW, floor(2.0 * u_dpiScale));
        float serifT = max(1.0, floor(3.0 * u_dpiScale));   // must match WorkAreaSerifPx in the scene builder

        float fromOuter = isOutFlag ? (f_size.x - f_localCoord.x) : f_localCoord.x;
        bool inBar = fromOuter < barW;
        bool inTopSerif = f_localCoord.y < serifT;
        bool inBottomSerif = f_localCoord.y >= f_size.y - serifT;
        if (!(inBar || inTopSerif || inBottomSerif)) discard;

        out_color = f_bodyColor;
        return;
    }

    // 9. Gap selection rectangle (ItemType 38)
    if (itemType == 38) {
        out_color = f_bodyColor;
        return;
    }

    // 10. Clip selection border (ItemType 40). Same quad as the clip, drawn after the transitions so the border
    // stays on top of a transition that overlaps the clip's edge. Same SDF / falloff the clip used to paint itself.
    if (itemType == 40) {
        vec2 bHalf = f_size * 0.5;
        float bDistSdf = BoxSDF(f_localCoord - bHalf, bHalf, 3.0 * u_dpiScale);
        float bCover = clamp(0.5 - bDistSdf / max(0.001, fwidth(bDistSdf)), 0.0, 1.0);
        float bLine = smoothstep(1.5 * u_dpiScale, 0.0, abs(bDistSdf + (1.2 * u_dpiScale)));
        float bAlpha = bLine * bCover * f_display.x;
        if ((int(f_display.w + 0.5) & 16) != 0) bAlpha *= 0.65; // dimmed (disabled) track, like the clip itself
        if (bAlpha <= 0.0) discard;
        vec3 bRgb = f_bodyColor.a > 0.0 ? f_bodyColor.rgb : vec3(1.0); // a tinted border (e.g. yellow: asset selected in the asset panel) or the default white
        out_color = vec4(bRgb, bAlpha);
        return;
    }

    vec2 halfSize = f_size * 0.5;
    vec2 p = f_localCoord - halfSize;

    bool isFullH = f_display.y > 0.5;
    vec2 pSDF = p;
    if (itemType >= 20 && !isFullH) {
        pSDF.y = max(p.y, -halfSize.y + 1.0);
    }

    float rad = 0.0;
    if (itemType < 20) {
        rad = 3.0 * u_dpiScale;
    } else if (itemType == 21) {
        if (p.x < 0.0) {
            if (p.y > 0.0) rad = 3.0 * u_dpiScale;
            else if (isFullH) rad = 3.0 * u_dpiScale;
        }
    } else if (itemType == 22) {
        if (p.x > 0.0) {
            if (p.y > 0.0) rad = 3.0 * u_dpiScale;
            else if (isFullH) rad = 3.0 * u_dpiScale;
        }
    }

    float dist = BoxSDF(pSDF, halfSize, rad);
    float alpha = clamp(0.5 - dist / max(0.001, fwidth(dist)), 0.0, 1.0);
    if (alpha <= 0.0) discard;

    vec4 finalColor;
    int flags = int(f_display.w + 0.5);
    bool isDisabled    = (flags & 1) != 0;
    bool isLinked      = (flags & 2) != 0;
    bool isGrouped     = (flags & 4) != 0;
    bool isReversed    = (flags & 8) != 0;
    bool isTrackDimmed = (flags & 16) != 0;
    bool isTrackLocked = (flags & 32) != 0;
    bool isFxDisabled  = (flags & 64) != 0;
    bool hasThumbnail  = (flags & 128) != 0;
    bool hasWaveform   = (flags & 256) != 0;
    bool isContinuous  = (flags & 512) != 0;
    bool is8x8Grid     = (flags & 1024) != 0;
    bool isViewLocked    = (flags & (1 << 22)) != 0;
    bool isTimeWarp    = (flags & (1 << 23)) != 0;
    bool hasVolumeLine      = (flags & (1 << 17)) != 0;
    bool isVolumeLineHot    = (flags & (1 << 18)) != 0;
    bool useLoudnessShading = (flags & (1 << 19)) != 0;
    int baseTile       = (flags >> 11) & 63;
    // Layer of the thumbnail array holding this clip's sheet. It is a float of its own (Media.y, only read by the thumbnail branch: a clip is a
    // waveform OR a thumbnail, never both), so the number of layers is not limited by the flag bits (bits 17..21 are free).
    int mediaSlot      = int(f_media.y + 0.5);

    int rowH = int(floor(32.0 * u_dpiScale));

    // 10. Clips (ItemType 0..19)
    if (itemType < 20) {
        float headerH = floor(18.0 * u_dpiScale);
        bool isHeader = f_localCoord.y < headerH;

        if (isHeader) {
            finalColor = f_headerColor;

            if (f_localCoord.y <= 1.0 * u_dpiScale) {
                finalColor.rgb = mix(finalColor.rgb, vec3(1.0), 0.22);
            }

            int curPixelX = int(floor(f_localCoord.x));
            int curPixelY = int(floor(f_localCoord.y));

            int cursorX  = int(floor(4.0 * u_dpiScale));
            int iconStep = int(floor(17.0 * u_dpiScale));
            int iconW    = int(floor(16.0 * u_dpiScale));

            if (curPixelX >= cursorX && curPixelX < cursorX + iconW) {
                int localX = curPixelX - cursorX;
                int iconRow = (itemType == 11) ? 23 : ((itemType == 10) ? 22 : (itemType == 9 ? 12 : itemType * 2));
                int ty = (iconRow * rowH) + curPixelY;
                float iconA = fetchAtlasA(ivec2(localX, ty));
                finalColor = mix(finalColor, vec4(1.0), iconA * 0.95);
            }
            cursorX += iconStep;

            if (isLinked) {
                if (curPixelX >= cursorX && curPixelX < cursorX + iconW) {
                    int localX = curPixelX - cursorX;
                    int ty = (21 * rowH) + curPixelY;
                    float linkA = fetchAtlasA(ivec2(localX, ty));
                    finalColor = mix(finalColor, vec4(1.0), linkA * 0.95);
                }
                cursorX += iconStep;
            }

            if (isGrouped) {
                if (curPixelX >= cursorX && curPixelX < cursorX + iconW) {
                    int localX = (curPixelX - cursorX) + iconW;
                    int ty = (21 * rowH) + curPixelY;
                    float grpA = fetchAtlasA(ivec2(localX, ty));
                    finalColor = mix(finalColor, vec4(1.0), grpA * 0.95);
                }
                cursorX += iconStep;
            }

            if (isReversed) {
                if (curPixelX >= cursorX && curPixelX < cursorX + iconW) {
                    int localX = (curPixelX - cursorX) + (2 * iconW);
                    int ty = (21 * rowH) + curPixelY;
                    float revA = fetchAtlasA(ivec2(localX, ty));
                    finalColor = mix(finalColor, vec4(1.0), revA * 0.95);
                }
                cursorX += iconStep;
            }

            if (isFxDisabled) {
                if (curPixelX >= cursorX && curPixelX < cursorX + iconW) {
                    int localX = (curPixelX - cursorX) + (3 * iconW);
                    int ty = (21 * rowH) + curPixelY;
                    float fxA = fetchAtlasA(ivec2(localX, ty));
                    finalColor = mix(finalColor, vec4(1.0), fxA * 0.95);
                }
                cursorX += iconStep;
            }

            if (isViewLocked) {
                if (curPixelX >= cursorX && curPixelX < cursorX + iconW) {
                    int localX = (curPixelX - cursorX) + (4 * iconW);
                    int ty = (21 * rowH) + curPixelY;
                    float lockA = fetchAtlasA(ivec2(localX, ty));
                    finalColor = mix(finalColor, vec4(1.0), lockA * 0.95);
                }
                cursorX += iconStep;
            }

            if (isTimeWarp) {
                if (curPixelX >= cursorX && curPixelX < cursorX + iconW) {
                    int localX = (curPixelX - cursorX) + (5 * iconW);
                    int ty = (21 * rowH) + curPixelY;
                    float warpA = fetchAtlasA(ivec2(localX, ty));
                    finalColor = mix(finalColor, vec4(1.0), warpA * 0.95);
                }
                cursorX += iconStep;
            }

            cursorX += int(floor(4.0 * u_dpiScale));
            int row20Y = 20 * rowH;

            int spd = int(f_itemState.w + 0.5);
            if (spd <= 0) spd = 100;
            int spdDigits = 1;
            if (spd >= 1000) spdDigits = 4;
            else if (spd >= 100) spdDigits = 3;
            else if (spd >= 10) spdDigits = 2;

            int digitW = int(floor(7.0 * u_dpiScale));
            int openW  = int(floor(5.0 * u_dpiScale));
            int closeW = int(floor(5.0 * u_dpiScale));
            int pctW   = int(floor(8.5 * u_dpiScale));
            int spdTotalW = (spd != 100) ? (openW + (spdDigits * digitW) + pctW + closeW) : 0;

            int titleSlot = int(floor(f_display.z + 0.5));
            if (titleSlot >= 0 && titleSlot < 128) {
                int titleRowY = (24 + titleSlot) * rowH;
                float textW = f_display.y > 0.0 ? f_display.y : (160.0 * u_dpiScale);

                float speedGap = (spd != 100) ? (4.0 * u_dpiScale) : 0.0;
                float rightPad = 6.0 * u_dpiScale;
                float reservedRight = rightPad + (spd != 100 ? (float(spdTotalW) + speedGap) : 0.0);

                float maxTitleW = max(0.0, f_size.x - float(cursorX) - reservedRight);
                bool overflows = textW > maxTitleW;

                float dotRadius = 1.1 * u_dpiScale;
                float dotSpacing = 3.5 * u_dpiScale;
                float ellipsisW = 3.0 * dotSpacing;
                float gapBeforeDots = 1.0 * u_dpiScale;

                float visibleTitleW;
                float ellipsisStartX = 0.0;

                if (overflows) {
                    visibleTitleW = max(0.0, maxTitleW - ellipsisW - gapBeforeDots);
                    ellipsisStartX = float(cursorX) + visibleTitleW + gapBeforeDots;
                } else {
                    visibleTitleW = textW;
                }

                if (curPixelX >= cursorX && curPixelX < int(float(cursorX) + visibleTitleW)) {
                    int localX = curPixelX - cursorX;
                    int ty = titleRowY + curPixelY;
                    float textA = fetchAtlasA(ivec2(localX, ty));
                    finalColor = mix(finalColor, vec4(1.0), textA * 0.95);
                }

                if (overflows && maxTitleW >= ellipsisW && curPixelX >= int(ellipsisStartX) && curPixelX < int(ellipsisStartX + ellipsisW)) {
                    float baseY = floor(11.5 * u_dpiScale);
                    float d1 = length(vec2(float(curPixelX) - (ellipsisStartX + 0.5 * dotSpacing), float(curPixelY) - baseY));
                    float d2 = length(vec2(float(curPixelX) - (ellipsisStartX + 1.5 * dotSpacing), float(curPixelY) - baseY));
                    float d3 = length(vec2(float(curPixelX) - (ellipsisStartX + 2.5 * dotSpacing), float(curPixelY) - baseY));
                    float dDot = min(min(d1, d2), d3);
                    float dotA = clamp(0.5 - (dDot - dotRadius) / max(0.001, fwidth(dDot)), 0.0, 1.0);
                    finalColor = mix(finalColor, vec4(1.0), dotA * 0.95);
                }

                if (overflows) {
                    cursorX = int(ellipsisStartX + ellipsisW);
                } else {
                    cursorX = cursorX + int(ceil(visibleTitleW));
                }
            } else {
                // No name row for this clip (titleSlot < 0, or beyond the atlas): the label "Unknown" (atlas row 19, x = 0, see TextAtlasManager)
                int unknownW = int(floor(56.0 * u_dpiScale));
                if (curPixelX >= cursorX && curPixelX < cursorX + unknownW) {
                    int localX = curPixelX - cursorX;
                    int ty = (19 * rowH) + curPixelY;
                    float textA = fetchAtlasA(ivec2(localX, ty));
                    finalColor = mix(finalColor, vec4(1.0), textA * 0.95);
                }
                cursorX += unknownW;
            }

            if (spd != 100) {
                int spdStartX = cursorX + int(floor(4.0 * u_dpiScale));
                int spdEndX   = spdStartX + spdTotalW;

                if (int(f_size.x) >= spdEndX + int(floor(6.0 * u_dpiScale)) && curPixelX >= spdStartX && curPixelX < spdEndX) {
                    int rx = curPixelX - spdStartX;
                    int glyphSampleX = -1;

                    if (rx < openW) {
                        glyphSampleX = int(floor(79.0 * u_dpiScale)) + rx;
                    } else if (rx < openW + (spdDigits * digitW)) {
                        int dRx = rx - openW;
                        int dPos = dRx / digitW;
                        int pwr = spdDigits - 1 - dPos;
                        int div = 1;
                        if (pwr == 1) div = 10;
                        else if (pwr == 2) div = 100;
                        else if (pwr == 3) div = 1000;

                        int dVal = (spd / div) % 10;
                        int inX = dRx % digitW;
                        glyphSampleX = (dVal * digitW) + inX;
                    } else if (rx < openW + (spdDigits * digitW) + pctW) {
                        int pRx = rx - (openW + (spdDigits * digitW));
                        glyphSampleX = int(floor(70.0 * u_dpiScale)) + pRx;
                    } else {
                        int cRx = rx - (openW + (spdDigits * digitW) + pctW);
                        glyphSampleX = int(floor(84.0 * u_dpiScale)) + cRx;
                    }

                    if (glyphSampleX >= 0) {
                        int sampleY = row20Y + curPixelY;
                        float spdA = fetchAtlasA(ivec2(glyphSampleX, sampleY));
                        finalColor = mix(finalColor, vec4(0.85, 0.90, 0.96, 1.0), spdA * 0.88);
                    }
                }
            }
        } else {
            // Clip Body
            float bodyH = f_size.y - headerH;
            float bodyY = f_localCoord.y - headerH;
            float normY = clamp(bodyY / max(1.0, bodyH), 0.0, 1.0);

            if ((itemType == 1 || itemType == 6) && hasWaveform) {   // audio (1) and sequence (6) clips
                // Volume graph: flat baseline, peaks go up only. Stereo = two lanes (L on top, R below), mono = one lane.
                // The CPU supplies one exact peak pair per screen-pixel column of this clip
                // (media.x = lane mode, media.y = texture row, media.z = first clip-local column stored (negative = offset into a row shared with other clips of the same source), media.w = column count).
                const float WAVE_DB_FLOOR = -60.0;   // dBFS that maps to the baseline; 0 dBFS maps to the lane top

                int waveRow = int(f_media.y + 0.5);
                int waveCol = int(floor(f_localCoord.x)) - int(floor(f_media.z + 0.5));   // floor: media.z is negative for a clip that shares a row with other clips of its source
                waveCol = clamp(waveCol, 0, max(0, int(f_media.w + 0.5) - 1));
                vec2 amp = texelFetch(sampler2D(PeaksTex, PointSamp), ivec2(waveCol, waveRow), 0).rg;
                bool stereo = f_media.x > 1.5 && f_media.x < 2.5;   // 2 = two lanes
                bool combined = f_media.x > 2.5;                     // 3 = stereo mixed into one lane (loudest of L/R)

                float pad = floor(2.0 * u_dpiScale);
                float areaH = max(1.0, bodyH - 2.0 * pad);
                float laneGap = stereo ? max(1.0, floor(2.0 * u_dpiScale)) : 0.0;
                float laneH = max(1.0, stereo ? (areaH - laneGap) * 0.5 : areaH);
                float y = bodyY - pad;

                bool inLane = (y >= 0.0 && y < areaH);
                float laneY = y;
                float a = combined ? max(amp.x, amp.y) : amp.x;
                if (stereo) {
                    if (y >= laneH + laneGap) {
                        laneY = y - (laneH + laneGap);
                        a = amp.y;
                    } else if (y >= laneH) {
                        inLane = false; // gap between the two lanes
                    }
                }

                float fromBottom = laneH - laneY;                                  // px above the lane baseline
                float gainDb = f_bodyColor.a;                                      // static clip + track dB (0 when baked per column)
                float rawDb = 20.0 * log(max(a, 1e-5)) * 0.4342944819;             // 20*log10(a)
                float db = (a > 1e-5) ? (rawDb + gainDb) : -120.0;
                float level = clamp((db - WAVE_DB_FLOOR) / (-WAVE_DB_FLOOR), 0.0, 1.0);
                float basePx = max(1.0, floor(1.0 * u_dpiScale));                  // baseline / silence line thickness
                float peakPx = level * laneH;

                float peakMask = inLane ? clamp(peakPx - fromBottom + 0.5, 0.0, 1.0) : 0.0;
                float baseMask = inLane ? clamp(basePx - fromBottom + 0.5, 0.0, 1.0) : 0.0;

                vec3 accent = f_headerColor.rgb;
                vec3 waveRgb;
                if (useLoudnessShading) {
                    // Single-color loudness shading derived from the clip's own label color:
                    // darker when quiet, full accent in the middle, brighter/whiter when loud, crisp peak crest.
                    float colLoud = clamp((db + 48.0) / 48.0, 0.0, 1.0);
                    vec3 quietRgb = mix(f_bodyColor.rgb, accent, 0.42 + 0.58 * clamp(colLoud / 0.55, 0.0, 1.0));
                    float hot = clamp((colLoud - 0.55) / 0.45, 0.0, 1.0);
                    waveRgb = mix(quietRgb, vec3(1.0), 0.72 * pow(hot, 1.35));
                    float crest = (peakPx > basePx + 0.5) ? smoothstep(peakPx - 1.75 * u_dpiScale, peakPx, fromBottom) * peakMask : 0.0;
                    vec3 crestRgb = mix(accent, vec3(1.0), 0.35 + 0.55 * colLoud);
                    waveRgb = mix(waveRgb, crestRgb, 0.65 * crest);
                    if (db >= -0.5) {
                        waveRgb = mix(waveRgb, vec3(1.0), 0.55);
                    }
                } else {
                    float frac = clamp(fromBottom / laneH, 0.0, 1.0);
                    waveRgb = mix(accent, mix(accent, vec3(1.0), 0.40), frac);
                    waveRgb = mix(waveRgb, vec3(0.96, 0.30, 0.28), smoothstep(0.96, 0.99, frac));  // near 0 dBFS
                }

                vec3 baseRgb = accent;
                float waveMask = max(peakMask, baseMask * 0.45);                   // silence = dim flat line
                vec3 outRgb = (peakMask >= baseMask * 0.45) ? waveRgb : baseRgb;
                finalColor = vec4(mix(f_bodyColor.rgb, outRgb, waveMask), 1.0);

                if (hasVolumeLine && bodyH >= 14.0 * u_dpiScale) {
                    float lineNorm = (gainDb >= 0.0)
                        ? (0.25 * (1.0 - clamp(gainDb / 15.0, 0.0, 1.0)))
                        : (0.25 + 0.75 * clamp(-gainDb / 60.0, 0.0, 1.0));
                    float lineY = pad + lineNorm * areaH;
                    float lineHalf = (isVolumeLineHot ? 1.0 : 0.55) * u_dpiScale;
                    float lineMask = clamp(lineHalf - abs(bodyY - lineY) + 0.5, 0.0, 1.0);
                    finalColor.rgb = mix(finalColor.rgb, vec3(1.0), lineMask * (isVolumeLineHot ? 0.95 : 0.38));
                }
            } else if (hasThumbnail) {
                // Match the 240:135 (16:9) aspect ratio of the 8x8 sheet tiles
                // Per-clip tile aspect (w/h) from the CPU; 16:9 only as a fallback when unknown
                float tileAspect = f_media.x > 0.01 ? f_media.x : (16.0 / 9.0);
                float thumbW = bodyH * tileAspect;
                // Half-texel inset derived from the real layer size (prevents tile bleed)
                vec2 halfTexel = 0.5 / vec2(textureSize(CatTex, 0).xy);

                if (isContinuous && is8x8Grid) {
                    // Continuous seamless filmstrip tiling
                    float tileW = thumbW;
                    float tileCoord = f_localCoord.x / max(1.0, tileW);
                    int tileOffset = int(floor(tileCoord));
                    float localTileX = fract(tileCoord);

                    // 1. Calculate the timeline frame where this thumbnail tile starts
                    float tileStartPx = float(tileOffset) * tileW;
                    float timelineFrames = tileStartPx / max(0.0001, u_zoom * u_dpiScale);

                    // 2. Adjust for clip speed and convert to source media frames
                    float speed = max(0.01, f_itemState.w / 100.0);
                    float mediaFrames = timelineFrames * speed;

                    // 3. Unpack framesPerTile and compute the exact sprite sheet tile offset
                    int framesPerTile = int(f_itemState.y + 0.5) / 10;
                    if (framesPerTile <= 0) framesPerTile = 60;
                    int tileAdvance = int(floor(mediaFrames / float(framesPerTile)));

                    // 4. Advance from baseTile (or step backwards if clip is reversed)
                    int currentTile = isReversed ? clamp(baseTile - tileAdvance, 0, 63)
                                                 : clamp(baseTile + tileAdvance, 0, 63);
                    int col = currentTile % 8;
                    int row = currentTile / 8;

                    // Half-texel sub-grid clamp to guarantee 0 border bleeding between adjacent tiles
                    float uMin = float(col) / 8.0 + halfTexel.x;
                    float uMax = float(col + 1) / 8.0 - halfTexel.x;
                    float vMin = float(row) / 8.0 + halfTexel.y;
                    float vMax = float(row + 1) / 8.0 - halfTexel.y;

                    float u = clamp((float(col) + localTileX) / 8.0, uMin, uMax);
                    float v = clamp((float(row) + normY) / 8.0, vMin, vMax);

                    vec4 thumb = texture(sampler2DArray(CatTex, LinearSamp), vec3(u, v, float(mediaSlot)));
                    finalColor = mix(f_bodyColor, thumb, 0.95);
                } else if (f_localCoord.x < thumbW) {
                    float localTileX = f_localCoord.x / thumbW;
                    vec2 uv;
                    if (is8x8Grid) {
                        int col = baseTile % 8;
                        int row = baseTile / 8;

                        float uMin = float(col) / 8.0 + halfTexel.x;
                        float uMax = float(col + 1) / 8.0 - halfTexel.x;
                        float vMin = float(row) / 8.0 + halfTexel.y;
                        float vMax = float(row + 1) / 8.0 - halfTexel.y;

                        uv.x = clamp((float(col) + localTileX) / 8.0, uMin, uMax);
                        uv.y = clamp((float(row) + normY) / 8.0, vMin, vMax);
                    } else {
                        uv = vec2(localTileX, normY);
                    }

                    vec4 thumb = texture(sampler2DArray(CatTex, LinearSamp), vec3(uv, float(mediaSlot)));
                    thumb.rgb *= mix(1.0, 0.92, normY);
                    finalColor = mix(f_bodyColor, thumb, 0.95);

                    if (f_size.x > thumbW) {
                        float sepDist = abs(f_localCoord.x - thumbW);
                        if (sepDist <= 1.0 * u_dpiScale) {
                            finalColor.rgb = mix(finalColor.rgb, vec3(0.0), 0.70);
                        }
                    }
                } else {
                    finalColor = f_bodyColor;
                }
            } else {
                finalColor = f_bodyColor;
            }
        }

        if (isDisabled) {
            float luma = dot(finalColor.rgb, vec3(0.299, 0.587, 0.114));
            finalColor.rgb = vec3(luma);
        }

        if (isTrackDimmed) finalColor.rgb *= 0.40;
        if (isTrackLocked) {
            // Still readable (thumbnails / waveform stay visible), but clearly "frozen": slightly desaturated
            // and dimmed, with the same fine hatch as the lane drawn as thin dark lines.
            float lockLuma = dot(finalColor.rgb, vec3(0.299, 0.587, 0.114));
            finalColor.rgb = mix(finalColor.rgb, vec3(lockLuma), 0.40) * 0.80;
            finalColor.rgb = mix(finalColor.rgb, vec3(0.0), LockHatch() * 0.32);
        }

        int selectMode = int(f_itemState.x + 0.5);
        bool selHead = (selectMode == 2 || selectMode == 4);
        bool selTail = (selectMode == 3 || selectMode == 4);

        int edgeHover = int(f_itemState.y + 0.5) % 10;
        bool hovHead = (edgeHover == 1 || edgeHover == 3 || edgeHover == 5);
        bool hovTail = (edgeHover == 2 || edgeHover == 4 || edgeHover == 6);
        const vec3 limitRed = vec3(0.94, 0.27, 0.27); // 5 / 6: resize cannot extend this edge any further

        float washWidth = min(28.0 * u_dpiScale, f_size.x * 0.40);

        if (selHead || hovHead) {
            bool activeHead = (edgeHover == 3);
            bool limitHead = (edgeHover == 5);
            vec3 headColor = limitHead ? limitRed : (activeHead ? vec3(0.96, 0.62, 0.04) : (selHead ? vec3(1.0, 0.74, 0.10) : vec3(0.22, 0.74, 0.97)));
            if (f_localCoord.x <= washWidth) {
                float t = f_localCoord.x / washWidth;
                float wAlpha = (1.0 - t) * (1.0 - t) * (selHead || activeHead || limitHead ? 0.75 : 0.52);
                finalColor.rgb = mix(finalColor.rgb, headColor, wAlpha);
            }
        }

        if (selTail || hovTail) {
            bool activeTail = (edgeHover == 4);
            bool limitTail = (edgeHover == 6);
            vec3 tailColor = limitTail ? limitRed : (activeTail ? vec3(0.96, 0.62, 0.04) : (selTail ? vec3(1.0, 0.74, 0.10) : vec3(0.22, 0.74, 0.97)));
            float dTail = f_size.x - f_localCoord.x;
            if (dTail <= washWidth) {
                float t = dTail / washWidth;
                float wAlpha = (1.0 - t) * (1.0 - t) * (selTail || activeTail || limitTail ? 0.75 : 0.52);
                finalColor.rgb = mix(finalColor.rgb, tailColor, wAlpha);
            }
        }

        // selectMode == 1 (fully selected): the border is a separate overlay item (type 40), drawn after the transitions
    }
    // 11. Transitions
    else {
        finalColor = f_bodyColor;
        float normX = clamp(f_localCoord.x / max(1.0, f_size.x), 0.0, 1.0);
        float normY = clamp(f_localCoord.y / max(1.0, f_size.y), 0.0, 1.0);

        int statusMode = int(f_itemState.x + 0.5);
        int edgeHover  = int(f_itemState.y + 0.5);

        bool isSelected = (statusMode & 1) != 0;
        bool isHotspot  = (statusMode & 2) != 0;

        if (itemType == 21) {
            float len = length(f_size);
            float d = (f_localCoord.y * f_size.x - f_localCoord.x * f_size.y) / max(1.0, len);

            float fillMask = clamp(0.5 + d / (1.0 * u_dpiScale), 0.0, 1.0);
            finalColor.rgb = mix(finalColor.rgb, vec3(1.0), fillMask * 0.16);

            float lineAlpha = clamp(1.0 - abs(d) / (1.0 * u_dpiScale), 0.0, 1.0);
            finalColor.rgb = mix(finalColor.rgb, vec3(1.0), lineAlpha * 0.40);
        } else if (itemType == 22) {
            float len = length(f_size);
            float d = (f_localCoord.x * f_size.y + f_localCoord.y * f_size.x - f_size.x * f_size.y) / max(1.0, len);

            float fillMask = clamp(0.5 + d / (1.0 * u_dpiScale), 0.0, 1.0);
            finalColor.rgb = mix(finalColor.rgb, vec3(1.0), fillMask * 0.16);

            float lineAlpha = clamp(1.0 - abs(d) / (1.0 * u_dpiScale), 0.0, 1.0);
            finalColor.rgb = mix(finalColor.rgb, vec3(1.0), lineAlpha * 0.40);
        } else {
            float cutX = f_size.x * f_itemState.w;
            float cutDist = abs(f_localCoord.x - cutX);

            float cutAlpha = clamp(1.0 - cutDist / (1.0 * u_dpiScale), 0.0, 1.0);
            if (cutAlpha > 0.0 && mod(f_localCoord.y, 4.0 * u_dpiScale) <= 2.0 * u_dpiScale) {
                finalColor.rgb = mix(finalColor.rgb, vec3(1.0), cutAlpha * 0.86);
            }

            if (f_localCoord.x < cutX) {
                float leftW = max(1.0, cutX);
                float lenL = length(vec2(leftW, f_size.y));
                float dL = (f_localCoord.x * f_size.y + f_localCoord.y * leftW - leftW * f_size.y) / max(1.0, lenL);

                float fillMask = clamp(0.5 + dL / (1.0 * u_dpiScale), 0.0, 1.0);
                finalColor.rgb = mix(finalColor.rgb, vec3(1.0), fillMask * 0.16);

                float lineAlpha = clamp(1.0 - abs(dL) / (1.0 * u_dpiScale), 0.0, 1.0);
                finalColor.rgb = mix(finalColor.rgb, vec3(1.0), lineAlpha * 0.40);
            } else {
                float rightW = max(1.0, f_size.x - cutX);
                float relX = f_localCoord.x - cutX;
                float lenR = length(vec2(rightW, f_size.y));
                float dR = (f_localCoord.y * rightW - relX * f_size.y) / max(1.0, lenR);

                float fillMask = clamp(0.5 + dR / (1.0 * u_dpiScale), 0.0, 1.0);
                finalColor.rgb = mix(finalColor.rgb, vec3(1.0), fillMask * 0.16);

                float lineAlpha = clamp(1.0 - abs(dR) / (1.0 * u_dpiScale), 0.0, 1.0);
                finalColor.rgb = mix(finalColor.rgb, vec3(1.0), lineAlpha * 0.40);
            }
        }

        if (isHotspot && edgeHover == 0) {
            float hsMinY = f_size.y * (5.0 / 18.0);
            float hsMaxY = f_size.y * (13.0 / 18.0);

            float hsMinX = 0.0;
            float hsMaxX = f_size.x;
            if (itemType == 11) hsMinX = f_size.x * (4.0 / 12.0);
            else if (itemType == 12) hsMaxX = f_size.x * (8.0 / 12.0);

            if (f_localCoord.x >= hsMinX && f_localCoord.x <= hsMaxX &&
                f_localCoord.y >= hsMinY && f_localCoord.y <= hsMaxY) 
            {
                finalColor.rgb = mix(finalColor.rgb, vec3(0.22, 0.74, 0.97), 0.22); // hotspot hover fill
                float dEdge = min(min(abs(f_localCoord.x - hsMinX), abs(f_localCoord.x - hsMaxX)),
                                  min(abs(f_localCoord.y - hsMinY), abs(f_localCoord.y - hsMaxY)));
                if (dEdge <= 1.0 * u_dpiScale) {
                    finalColor.rgb = mix(finalColor.rgb, vec3(1.0), 0.70);
                }
            }
        }

        float borderDist = 1.0 * u_dpiScale;
        if (itemType == 11 && f_localCoord.x >= f_size.x - borderDist) {
            finalColor.rgb = mix(finalColor.rgb, vec3(1.0), 0.35);
        } else if (itemType == 12 && f_localCoord.x <= borderDist) {
            finalColor.rgb = mix(finalColor.rgb, vec3(1.0), 0.35);
        } else if (itemType == 10 && (f_localCoord.x <= borderDist || f_localCoord.x >= f_size.x - borderDist)) {
            finalColor.rgb = mix(finalColor.rgb, vec3(1.0), 0.35);
        }

        if (f_size.y >= 20.0 * u_dpiScale) {
            int transTitleIdx = int(f_display.z + 0.5);
            transTitleIdx = clamp(transTitleIdx, 0, 47);
            int transRow = 152 + (transTitleIdx % 16);                                  // names: 3 columns x 16 rows after the clip titles (TextAtlasManager)
            float transColX = floor(340.0 * u_dpiScale) * float(transTitleIdx / 16);
            int curPixX  = int(floor(f_localCoord.x));
            int curPixY  = int(floor(f_localCoord.y));

            float availW = f_size.x - (8.0 * u_dpiScale);
            float curSlotW = 0.0;
            float slotAtlasX = 0.0;

            if (availW >= 96.0 * u_dpiScale) {
                curSlotW = 92.0 * u_dpiScale;
                slotAtlasX = 0.0;
            } else if (availW >= 75.0 * u_dpiScale) {
                curSlotW = 73.0 * u_dpiScale;
                slotAtlasX = 150.0 * u_dpiScale;
            } else if (availW >= 52.0 * u_dpiScale) {
                curSlotW = 51.0 * u_dpiScale;
                slotAtlasX = 235.0 * u_dpiScale;
            } else if (availW >= 36.0 * u_dpiScale) {
                curSlotW = 35.0 * u_dpiScale;
                slotAtlasX = 295.0 * u_dpiScale;
            }

            if (curSlotW > 0.0) {
                int startX = int(floor((f_size.x - curSlotW) * 0.5));
                int midY   = int(floor(f_size.y * 0.5));
                int halfH  = int(floor(9.0 * u_dpiScale));

                if (curPixX >= startX && curPixX < startX + int(curSlotW) && abs(curPixY - midY) <= halfH) {
                    int sampleX = int(floor(slotAtlasX + transColX)) + (curPixX - startX);
                    int sampleY = (transRow * rowH) + (curPixY - midY + halfH);
                    float textA = fetchAtlasA(ivec2(sampleX, sampleY));
                    vec4 textCol = isSelected ? vec4(1.0) : vec4(0.85, 0.88, 0.95, 1.0);
                    finalColor = mix(finalColor, textCol, textA * 0.92);
                }
            }
        }

        if (isSelected) {
            float sBorder = 1.5 * u_dpiScale;
            if (f_localCoord.x <= sBorder || f_localCoord.x >= f_size.x - sBorder ||
                f_localCoord.y <= sBorder || f_localCoord.y >= f_size.y - sBorder) 
            {
                finalColor = vec4(1.0);
            }
        }

        // Resizable edge hover: same blue as the clip edge hover (soft wash + a solid edge line)
        float hlW = 2.0 * u_dpiScale;
        float trWash = min(18.0 * u_dpiScale, f_size.x * 0.40);
        if (edgeHover == 1 || edgeHover == 2) {
            float dEdgeHl = (edgeHover == 1) ? f_localCoord.x : (f_size.x - f_localCoord.x);
            if (dEdgeHl <= trWash) {
                float tW = dEdgeHl / trWash;
                finalColor.rgb = mix(finalColor.rgb, vec3(0.22, 0.74, 0.97), (1.0 - tW) * (1.0 - tW) * 0.52);
            }
            if (dEdgeHl <= hlW) {
                finalColor.rgb = vec3(0.22, 0.74, 0.97);
            }
        }
    }

    float instanceAlpha = f_display.x;
    if (isTrackDimmed) instanceAlpha *= 0.65;
    out_color = vec4(finalColor.rgb, finalColor.a * alpha * instanceAlpha);
}