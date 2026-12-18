#version 450
layout(location = 0) in vec2 v_localPos;
layout(location = 1) in vec4 i_bounds;
layout(location = 2) in vec4 i_bodyColor;
layout(location = 3) in vec4 i_headerColor;
layout(location = 4) in vec4 i_itemState;
layout(location = 5) in vec4 i_display;
layout(location = 6) in vec4 i_media;

layout(set = 0, binding = 0) uniform Uniforms {
    vec2 u_resolution;
    float u_scrollOffset;
    float u_zoom;
    float u_totalPeaks;
    float u_peaksTexWidth;
    float u_peaksTexHeight;
    float u_dpiScale;
};

layout(location = 0) out vec2 f_localCoord;
layout(location = 1) out vec2 f_size;
layout(location = 2) out vec4 f_bodyColor;
layout(location = 3) out vec4 f_headerColor;
layout(location = 4) out vec4 f_itemState;
layout(location = 5) out vec4 f_display;
layout(location = 6) out vec4 f_media;

void main() {
    int itemType = int(i_itemState.z + 0.5);

    // Horizontal bounds: i_bounds.x = StartFrame, i_bounds.z = EndFrame
    float screenX0 = ((i_bounds.x * u_zoom) - u_scrollOffset) * u_dpiScale;
    float screenX1 = ((i_bounds.z * u_zoom) - u_scrollOffset) * u_dpiScale;
    float screenX = screenX0;
    float screenW = max(1.0, screenX1 - screenX0);

    // Vertical bounds: i_bounds.y = TopY_Px, i_bounds.w = Height_Px
    float screenY = i_bounds.y;
    float screenH = max(1.0, i_bounds.w);

    // Items 30 + 37 (playhead needle + cap) share one pixel-snapped centre column, so the cap is exactly
    // centred on the needle and neither shimmers/blurs while zooming or scrolling at fractional positions.
    // The needle is 1 logical px wide; the cap's width has the same parity (odd/even px) as the needle,
    // so the cap's centre lands exactly on the needle's centre at any DPI.
    float needleW = max(1.0, floor(u_dpiScale + 0.5));
    bool needleOdd = mod(needleW, 2.0) > 0.5;
    float playheadCenterX = needleOdd ? floor(screenX0) + 0.5 : floor(screenX0 + 0.5);

    // Item 30: Playhead needle
    if (itemType == 30) {
        screenW = needleW;
        screenX = playheadCenterX - screenW * 0.5;
    }
    // Item 31: Horizontal divider line
    else if (itemType == 31) {
        screenX = 0.0;
        screenW = u_resolution.x;
        screenH = max(1.0, i_bounds.w);
    }
    // Item 32: Marquee rubber-band box
    else if (itemType == 32) {
        screenX = i_bounds.x;
        screenY = i_bounds.y;
        screenW = max(1.0, i_bounds.z);
        screenH = max(1.0, i_bounds.w);
    }
    // Item 33: Track lane background
    else if (itemType == 33) {
        screenX = 0.0;
        screenW = u_resolution.x;
        screenH = i_bounds.w;
    }
    // Item 34: Ruler lane background
    else if (itemType == 34) {
        screenX = 0.0;
        screenW = u_resolution.x;
        screenY = 0.0;
        screenH = i_bounds.w;
    }
    // Item 35: Ruler Tick Line
    else if (itemType == 35) {
        screenX = screenX0 - (0.5 * u_dpiScale);
        screenW = max(1.0, 1.0 * u_dpiScale);
        screenY = i_bounds.y;
        screenH = i_bounds.w;
    }
    // Item 36: Ruler Timecode Label (71px wide at 1.0 dpi)
    else if (itemType == 36) {
        float labelW = floor(71.0 * u_dpiScale);
        bool isOriginLeftAligned = i_itemState.w > 0.5;

        // Origin at Frame 0 starts right next to the tick; all other timestamps center on their tick
        if (isOriginLeftAligned) {
            screenX = screenX0 + (2.0 * u_dpiScale);
        } else {
            screenX = screenX0 - (labelW * 0.5);
        }

        screenW = labelW;
        screenY = i_bounds.y;
        screenH = i_bounds.w;
    }
    // Item 37: Playhead cap badge (pentagon)
    else if (itemType == 37) {
        float capW = 2.0 * floor(5.5 * u_dpiScale) + (needleOdd ? 1.0 : 0.0);   // 11px at 100%
        screenX = playheadCenterX - capW * 0.5;
        screenW = capW;
        screenY = i_bounds.y;
        screenH = i_bounds.w;
    }
    // Item 39: Work-area In/Out flag (bracket). itemState.w: 0 = In (serifs point right), 1 = Out (serifs point left).
    // The quad is anchored to the playhead-style pixel-snapped column, so the flag's outer edge lines up exactly
    // with the 1px lane line (item 30) drawn at the same frame, at any DPI.
    else if (itemType == 39) {
        float flagW = floor(8.0 * u_dpiScale);
        bool isOutFlag = i_itemState.w > 0.5;
        float lineLeft = playheadCenterX - needleW * 0.5;
        screenX = isOutFlag ? (lineLeft + needleW - flagW) : lineLeft;
        screenW = flagW;
        screenY = i_bounds.y;
        screenH = i_bounds.w;
    }

    vec2 pixelPos = vec2(screenX, screenY) + (v_localPos * vec2(screenW, screenH));
    vec2 ndc = (pixelPos / u_resolution) * 2.0 - 1.0;
    gl_Position = vec4(ndc.x, -ndc.y, 0.0, 1.0);

    f_localCoord = v_localPos * vec2(screenW, screenH);
    f_size = vec2(screenW, screenH);
    f_bodyColor = i_bodyColor;
    f_headerColor = i_headerColor;
    f_itemState = i_itemState;
    f_display = i_display;
    f_media = i_media;
}