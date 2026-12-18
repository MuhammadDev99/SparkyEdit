// Tracker.h - C API of the point tracker (compiled into VideoDecoder.dll, no dependencies, no GPU, no threads of its own).
//
// Follows ONE point through a video. Made to be fast: it never looks at a whole picture. For every frame the host reads only a small
// window of 8-bit luma around where the point is expected (vd_read_luma in VideoDecoder.h does that on the GPU: a few KB instead of 8 MB),
// and the tracker works on that window.
//
//   TkOptions o; tk_default_options(&o);
//   TkTracker *t = tk_create(&o);
//
//   // first frame: where is the point? (x, y in picture pixels, pixel centres at whole numbers: the middle of the top left pixel is 0, 0)
//   TkRoi r; tk_init_roi(t, x, y, &r);                        // the window to read
//   vd_read_luma(d, clip, time0, r.x, r.y, r.w, r.h, buf, r.w, NULL);
//   TkInitInfo info; tk_init(t, buf, r.w, &r, x, y, &info);   // info.texture: how well this spot can be tracked
//
//   // every next frame
//   for (...) {
//       tk_next_roi(t, &r);
//       vd_read_luma(d, clip, time, r.x, r.y, r.w, r.h, buf, r.w, NULL);
//       TkResult res; tk_track(t, buf, r.w, &r, &res);        // res.x, res.y, res.confidence
//   }
//   tk_destroy(t);
//
// HOW IT FINDS THE POINT (per frame, about 20 to 150 microseconds)
//   1. Predict: last position + smoothed velocity.
//   2. Coarse search: zero-mean normalised cross correlation of the patch over the whole search area on a 1/4 (or 1/2) size copy of the window.
//   3. Refine at 1/2 and at full size (whole pixels), then sub-pixel: inverse compositional Lucas-Kanade (translation) with the brightness and
//      contrast of the patch normalised away, so fades, flicker and exposure changes do not move the point.
//   4. Drift guard: the patch is kept twice, the ORIGINAL from the first frame and a RECENT one that follows slow changes (turning, zooming,
//      lighting). The recent one finds the point, then the original pulls the result back when it still matches. A track therefore does not
//      wander off over a long shot the way a "match the previous frame" tracker does.
//   5. Confidence = normalised correlation with the patch, 0..1. Under the lost threshold the point is "lost": the position stays on the prediction,
//      the search grows and the tracker keeps looking (an object that is hidden for a few frames is found again).
#ifndef TRACKER_H
#define TRACKER_H

#ifdef _WIN32
#  ifdef VIDEODECODER_EXPORTS
#    define TK_API __declspec(dllexport)
#  else
#    define TK_API __declspec(dllimport)
#  endif
#else
#  define TK_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct TkTracker TkTracker;

typedef struct TkOptions {
    int   patch_size;        // side of the square patch in pixels, a multiple of 4, 16..64. Bigger = steadier, slower, worse on turning objects. Default 24
    int   search_radius;     // how far the point may move between two frames, in pixels, 8..256. Default 64
    float min_confidence;    // below this the point counts as lost, 0..1. A true match is almost always above 0.85. Default 0.70
    float anchor_confidence; // the original patch pulls the result back when it matches at least this well, 0..1. Default 0.78
    int   max_lost_frames;   // tk_track reports `stop` after this many lost frames in a row. Default 60
    float follow_confidence; // the RECENT patch is relearned from frames that match at least this well (after 3 good frames in a row), 0.5..0.99. Lower follows a slowly
                             // turning object further, higher is stricter in scenes full of lookalikes. Default 0.82
} TkOptions;

// A rectangle of the picture the host has to hand over. It may reach outside the picture: pixels outside must repeat the border pixels
// (vd_read_luma does that). w and h are never above TK_MAX_ROI.
typedef struct TkRoi { int x, y, w, h; } TkRoi;

enum { TK_MAX_ROI = 1024 };

typedef struct TkInitInfo {
    float texture;           // contrast of the patch (standard deviation of its luma, 0..~80). Under ~4 there is nothing to hold on to
    float distinctness;      // 0..1: how sharp the patch matches itself and not its neighbours (a corner is near 1, a straight edge or flat area near 0)
} TkInitInfo;

typedef struct TkResult {
    float x, y;              // where the point is, in picture pixels (sub-pixel)
    float confidence;        // 0..1
    int   lost;              // 1: under min_confidence; x, y are only the prediction
    int   stop;              // 1: lost for max_lost_frames in a row: the host should end the track
} TkResult;

TK_API void       tk_default_options(TkOptions *o);

// Returns NULL when the options are unusable (out of range values are clamped, so this only happens when `o` is NULL and memory fails).
TK_API TkTracker *tk_create(const TkOptions *o);
TK_API void       tk_destroy(TkTracker *t);

// The window to read for the FIRST picture, around (x, y).
TK_API void       tk_init_roi(const TkTracker *t, float x, float y, TkRoi *roi);

// Learns the patch at (x, y) from `gray` (8-bit luma of the window `roi`, `pitch` bytes per row). Returns 0 on success, -1 when the arguments do not fit.
// `info` may be NULL. A poor `info` is not an error: the caller decides (the user may want that spot anyway).
TK_API int        tk_init(TkTracker *t, const unsigned char *gray, int pitch, const TkRoi *roi, float x, float y, TkInitInfo *info);

// The window to read for the NEXT picture (around where the point is expected, bigger while it is lost).
TK_API void       tk_next_roi(const TkTracker *t, TkRoi *roi);

// Finds the point in the next picture. `gray` is the window from tk_next_roi (or any window that holds the whole search area; roi says where it sits).
// Returns 0 on success, -1 when the arguments do not fit (res is untouched).
TK_API int        tk_track(TkTracker *t, const unsigned char *gray, int pitch, const TkRoi *roi, TkResult *res);

// Moves the point to (x, y) by hand (the user corrected a bad frame) and relearns the patch there from the same window. Same arguments as tk_init,
// but the original patch is kept. Returns 0 on success.
TK_API int        tk_correct(TkTracker *t, const unsigned char *gray, int pitch, const TkRoi *roi, float x, float y);

#ifdef __cplusplus
}
#endif
#endif
