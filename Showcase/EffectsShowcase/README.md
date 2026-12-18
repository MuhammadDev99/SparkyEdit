# 10 New Effects Showcase

Open [EffectsShowcase.sparky](EffectsShowcase.sparky) in SparkyEdit to preview all 10 new shader effects across a 30-second (900-frame, 30 fps, 1280×720) timeline.

## Timeline Sections (Markers 01–10)

| Marker | Frame | Effect ID | What It Demonstrates |
|---|---|---|---|
| **01 · Film Halation** | 0 | `halation` | Red-amber 35mm film base light scatter around bright neon orbs. |
| **02 · Depth Z-Slice** | 90 | `depthslice` | Text-behind-subject compositing (`BEHIND SUBJECT` on Track 1 behind Track 2). |
| **03 · Depth LiDAR Scan** | 180 | `depthscan` | Animated 3D depth pulse wave and topographical contour lines. |
| **04 · Fluted & Prism Glass** | 270 | `flutedglass` | Optical ribbed glass pane on Track 1 refracting the live video underneath. |
| **05 · Light Trails** | 360 | `lighttrails` | Long-exposure highlight streaks over moving neon orbs. |
| **06 · Temporal Denoise** | 450 | `temporaldenoise` | Motion-aware multi-frame noise reduction on heavy ISO-noisy video. |
| **07 · Anisotropic Kuwahara** | 540 | `kuwahara` | Flow-guided painterly brushstrokes aligned to image contours. |
| **08 · Rain on Lens** | 630 | `rainlens` | Animated water droplets, wiped-clear trails, and mini-refraction. |
| **09 · Risograph Print** | 720 | `risograph` | 2-plate spot-ink overprinting with misregistration and stochastic grain. |
| **10 · Kodak Aerochrome** | 810 | `aerochrome` | False-color infrared film look (crimson foliage, deep cobalt sky). |

> **Tip for Sections 02 & 03 (Depth Effects):** Select `landscape_scene.png` in the Assets or Timeline, open the **Depth** panel, and click **Generate Depth** so `depthslice` and `depthscan` receive the cached Depth Pro 2 map.

## Regenerating Media

```bash
python3 Showcase/EffectsShowcase/generate_showcase.py
```
