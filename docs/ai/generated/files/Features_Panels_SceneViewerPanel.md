# Features/Panels/SceneViewerPanel (generated file list)

## Features/Panels/SceneViewerPanel/
- `DisplayRefresh.cs` (94) DisplayRefresh - The refresh rate of the monitor a window is on (Hz).
- `MeshPicker.cs` (365) MeshPicker, MeshBvh - What does NOT count as a hit, because it is not what the person sees as solid: the see-through parts (water, glass) and the texels an alpha tested material cuts out (leaves, fences, ...).
- `SceneFrameSlot.cs` (154) HudOp, SceneFramePacket, SceneFrameResult - One HUD picture's change since the last frame that reached the renderer (see HudImage).
- `SceneHud.cs` (583) HudButton, HudState, HudTheme, HudImage, SceneHud - The buttons of the scene viewer's toolbar and of its snap unit flyout.
- `SceneMath.cs` (762) SceneMath, SceneCamera, ViewGeometry - Small maths helpers of the scene viewer.
- `SceneSettingsWindow.cs` (459) SceneSettingsWindow : ISingleton<SceneSettingsWindow> - The Scene Settings window, opened by the sliders button of the Scene Viewer's toolbar.
- `SceneViewerPanelControl.Bench.cs` (714) SceneViewerPanelControl - The Scene Viewer benchmark (F8; F8 again cancels).
- `SceneViewerPanelControl.Cloud.cs` (409) SceneViewerPanelControl - The SOLVED SCENE of a video: select a video clip that has a camera track (the Track panel's "Solve camera") and the Scene Viewer * flies into the solved camera of the playhead frame (the view stands where the real camera
- `SceneViewerPanelControl.FlyDebug.cs` (155) SceneViewerPanelControl - Flight debugger: while the camera flies (WASD) every frame is measured, and the Logger window (group "SceneViewer", title "fly") gets - a line when the flight starts / stops (with the runtime's GC settings), - a "HITCH" 
- `SceneViewerPanelControl.FlyLoop.cs` (219) SceneViewerPanelControl - So a small thread does the pacing instead: it waits for the display (DwmFlush returns when the desktop compositor has put a new frame on the screen, once per refresh) and then posts ONE frame to the UI thread at Normal p
- `SceneViewerPanelControl.Geometry.cs` (1195) SceneViewerPanelControl
- `SceneViewerPanelControl.Input.cs` (1689) SceneViewerPanelControl
- `SceneViewerPanelControl.Modal.cs` (266) SceneViewerPanelControl - Blender-style G / S / R in the Scene Viewer (the camera viewer has the same keys, see CameraViewerWindow.BeginModal).
- `SceneViewerPanelControl.NavDebug.cs` (351) SceneViewerPanelControl - While you navigate: - "navigation started": the scene (items, model parts, triangles), the settings that cost frame time (shadows, resolution, cull distance, MSAA, present interval) - "HITCH": for every frame that took c
- `SceneViewerPanelControl.Particle.cs` (855) SceneViewerPanelControl - Particle mode of the scene viewer (the Particle button of the toolbar, key J like the Camera Viewer's Particle tool).
- `SceneViewerPanelControl.Path.cs` (950) SceneViewerPanelControl - The Motion Path tool in the 3D Scene Viewer (the camera viewer's K tool, here on M).
- `SceneViewerPanelControl.PathDraw.cs` (395) SceneViewerPanelControl - How the Motion Path tool DRAWS the paths in the Scene Viewer.
- `SceneViewerPanelControl.Pose.cs` (674) SceneViewerPanelControl - Pose mode of the scene viewer (the Pose button of the toolbar, key H).
- `SceneViewerPanelControl.Render.cs` (167) SceneViewerPanelControl - The hand-off between the UI thread (which works out the scene, the lines and the HUD) and the render thread (which owns the GPU and draws).
- `SceneViewerPanelControl.Stats.cs` (158) SceneViewerPanelControl - The counters in the top right corner of the Scene Viewer (F3 shows / hides them): - fps: how many frames per second the viewer really draws.
- `SceneViewerPanelControl.Text.cs` (177) SceneViewerPanelControl - Text mode of the scene viewer (the Text button of the toolbar, key T): the same typing on the picture as the Camera Viewer's Text mode (TextEditSession), but the click is a ray against the text's quad in the 3D world.
- `SceneViewerPanelControl.cs` (949) SceneViewerPanelControl : Border, IPanelShortcutHandler - It shows what the camera viewer (CameraViewerWindow, the final output) just decoded: the camera viewer publishes its pictures (FramePresented), this viewer draws the same textures again through its own camera, so nothing
- `SceneViewerWindow.cs` (79) SceneViewerWindow : ISingleton<SceneViewerWindow> - The window that holds the Scene Viewer.
- `StallWatch.cs` (167) StallWatch - canary: a thread that does nothing but read the clock in a tight loop.
