# Features/Panels/DepthPanel (generated file list)

## Features/Panels/DepthPanel/
- `DepthPanelControl.cs` (1040) DepthPanelControl : Grid - The Depth Generation panel (a tab of LeftPanelHost ): runs Depth Pro 2 on one or more selected video/image clips (Entire clip, In/Out range, or Entire source), caching per-source depth metadata and segments so already-ge
- `DepthPro2Client.cs` (446) DepthAnchorSpec, DepthImageRequest, DepthImageResponse, DepthVideoSpanRequest, DepthVideoSpanResponse, DepthExportSegmentSpec, +3 more
- `DepthRanges.cs` (568) ProbedVideoInfo, DepthRangeMode, FrameSpan, DepthClipTarget, SourceSpanPlan, DepthRanges
- `DepthStore.cs` (546) DepthFrameSpan, DepthSegmentMeta, DepthExportRecord, DepthSourceMeta, DepthStore
- `DepthView.cs` (167) DepthView - The viewer's depth view: while it is on, every frame of a video / image whose depth was generated shows its depth picture instead of the footage (frames without depth keep showing the video).
- `depth_worker.py` (1003) depth_to_disparity, compute_disp_bounds, resize_for_process_res, normalize_disp_u8, temporal_smooth_disp, render_depth_pair - Depth Pro 2 worker and CPU-only cached depth exporter for SparkyEdit.
