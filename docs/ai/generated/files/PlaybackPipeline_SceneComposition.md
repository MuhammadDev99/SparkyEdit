# PlaybackPipeline/SceneComposition (generated file list)

## PlaybackPipeline/SceneComposition/
- `AutoMotionBlur.cs` (201) AutoMotionBlur - The host half of Auto Motion Blur (Effects/Blur/automotionblur.speffect, its .hlsl carries the marker sparky:automotion ): works out, for every frame, the movement the shader blurs along, so nobody has to guess an angle.
- `BlendModes.cs` (34) BlendModes - The blend modes of the Opacity effect's "Blend Mode" parameter.
- `ContentMotion.cs` (406) ContentMotion - Finds how the PICTURE of a video moves between two frames (a camera pan, tilt, zoom or roll), from the two pictures alone: the movement Auto Motion Blur blurs along.
- `ContentMotionCache.cs` (553) ContentMotionCache - The movement of the PICTURE of every frame of a video file, measured (see ContentMotion) and remembered: what Auto Motion Blur blurs along.
- `DepthMeshBuilder.cs` (136) DepthMeshSettings, DepthMeshGrid, DepthMeshBuilder - Stage 10: the Transform's Depth Mesh numbers of one clip at one frame.
- `EffectReach.cs` (170) EffectReach - Room around the picture for effects that reach OUTSIDE it without measuring any movement (Glow: marker sparky:reach in its .hlsl).
- `EmitterShapes.cs` (239) EmitterShapes - Conventions: - The result is an offset from the emitter's centre, in frame heights, with +Y UP (the flat picture, which counts down, flips Y when it uses it) and +Z towards the viewer.
- `GltfLoader.cs` (1369) GltfLoader - Reads a glTF 2.0 file (.gltf with its .bin / image files next to it, or a self-contained .glb) into a ModelData.
- `GlyphTriangulator.cs` (278) GlyphTriangulator - Fills the outline of a glyph with triangles (the back face of 3D text).
- `HandheldOffset.cs` (141) HandheldOffset - The Handheld effect on a built-in 3D object (cube, sphere) or an imported model.
- `Homography.cs` (105) Homography - 2D projective maps (3x3, column-vector convention: [X Y W] = H * [x y 1]).
- `ModelData.cs` (116) ModelTextureFilter, ModelTexture, ModelMaterial, ModelPart, ModelData - How an imported model's texture is sampled.
- `ModelRasterizer.cs` (306) ModelRasterizer - Draws an imported 3D model (ModelData) into a square picture on the CPU, exactly like PrimitiveRasterizer does for the cube and the sphere: same picture format (BGRA8, STRAIGHT alpha, tightly packed), same rotation rules
- `ModelSkeleton.cs` (305) ModelSkinBinding, ModelSkeleton, ModelPose : IEquatable<ModelPose>, PoseMath, ModelPartSkin, SkinWorkspace, +1 more - How the joints of ONE glTF skin map onto the model's bones: a vertex stores a joint number of its skin, JointBones turns it into a bone of the ModelSkeleton, and InverseBind is that joint's inverse bind matrix (already i
- `MotionBlurMotion.cs` (338) MotionBlurMotion - Measures how a layer moves ON SCREEN from one frame to the next and writes it into the effects that ask for it (Motion Blur: its .hlsl carries the marker sparky:motion ).
- `ParticleCloud3D.cs` (276) CloudParticle, ParticleCloud, ParticleSimulation3D - One particle of a 3D cloud, in the emitter's LOCAL space (1 unit = one frame height, origin = the centre of the emitter's picture, +X right, +Y up, +Z towards the viewer).
- `ParticleEmitterGpu.cs` (156) ParticleEmitter, PictureEmitter, ParticleEmitterGpu - A 3D particle emitter at one moment, as the GPU needs it: a few dozen numbers and NO particles.
- `ParticleLibrary.cs` (406) ParticlePreset, ParticleLibrary - One ready-made particle look (smoke, fire, sparks ...): what a .spparticle file says, merged with the preset it extends.
- `ParticleQuick.cs` (187) ParticleQuickControl, ParticleQuick - LEGACY. One "quick control": the friendly sliders that used to sit at the top of the Particles effect (Size, Flame Height, Flicker, Fall Speed ...).
- `ParticleRenderer.cs` (724) ParticleRenderer - A particle is either the procedural round puff or, when Texture is set, a sprite (a picture, or one tile of a sprite sheet) drawn as a turned, optionally stretched quad.
- `ParticleSettings.cs` (531) ParticleEmitterShape, ParticlePictureWeight, ParticlePictureReveal, ParticleFill, ParticleLaunch, ParticleSheetMode, +2 more - Where the particles are born.
- `ParticleSprites.cs` (233) ParticleSprite, ParticleSprites - A picture a particle emitter draws its particles with (Texture), kept as premultiplied float RGBA with a full mip chain, so a small particle reads a small, filtered level instead of aliasing.
- `ParticleTemplateSections.cs` (308) TemplateControl, TemplateSection, ParticleTemplateSections - One friendly slider of a template section (Flame Height, Cloud Cover, Drop Size ...).
- `PictureFront.cs` (124) PictureFront - Stage 09: the FRONT of a picture, the line that sweeps over it.
- `PrimitiveRasterizer.cs` (176) PrimitiveRasterizer - Draws a built-in 3D object (cube / sphere) into a square picture on the CPU: orthographic camera, two lights, anti-aliased by 2x2 supersampling.
- `RenderMode.cs` (61) RenderMode - Whether a clip is part of the 3D scene or a flat 2D layer slapped over it.
- `RenderScene.cs` (107) RenderLayer, RenderScene, LayerEffect - One thing to draw: a clip's picture, where it goes and how opaque it is.
- `SceneBuilder.cs` (1440) SceneBuilder - Draw order (see RenderMode): first the 3D scene (built-in 3D objects and video / image clips switched to 3D), sorted by their distance from the camera, farthest first, WITHOUT looking at the track; then the 2D layers (vi
- `SceneCamera.cs` (35) SceneCamera, SceneDepthOfField - The camera clip that frames the scene at one frame (see CameraOf).
- `SceneEnvironment.cs` (51) SceneLightType, SceneLight, SceneEnvironment - The kinds of light the renderer understands.
- `SceneListener.cs` (102) SceneListener - Where the 3D audio listener (the "ears" of the 3D speakers) stands.
- `ScenePolicy.cs` (91) ScenePolicy - World space (what the renderer receives): X right, Y UP, Z toward the viewer.
- `SceneSettings.Persistence.cs` (222) SceneViewState, ScenePose, SceneSettings - What the Scene Viewer remembers besides the options: where its camera is and the state of its toolbar (tool, pivot, space, snapping).
- `SceneSettings.cs` (255) SceneSettings - The options of the scene that the user can change while working (Scene Viewer -> Scene Settings window).
- `SceneSky.cs` (333) SkySettings, SceneSky - The raw values of a Sky clip's "Sky" effect at one frame (what the user keyframes).
- `TextBidi.cs` (326) TextBidi - Implemented: P2/P3 (paragraph direction from the first strong letter), W1-W7, N1-N2, I1-I2, L1 (trailing blanks take the paragraph direction), LRM / RLM / ALM.
- `TextRasterizer.Extrude.cs` (513) TextRasterizer, TextSolid - 3D text: the letters as a real solid.
- `TextRasterizer.cs` (1599) TextRasterizer - Layout and hit-testing (SizeOf, IndexAt) use cached SKFont metrics directly in memory (microseconds, no bitmaps or files).
- `TextShaping.cs` (500) ShapedGlyph, ShapeRun, ShapedLine, TextShaping - One positioned glyph of a shaped line: X / Y are the pen position of the glyph (pixels, Y down) relative to the line's left edge and baseline.
- `ViewportProjection.cs` (57) ViewportProjection, SceneProjection - How a camera clip looks at the layers (its Projection setting).

## PlaybackPipeline/SceneComposition/SceneTransitions/
- `SceneTransitionCompiler.cs` (168) SceneTemplateGlobals, SceneBakeResult, SceneTransitionCompiler - Globals object passed into Stage 11 C# scene transition templates.
- `SceneTransitionContext.cs` (416) SceneObjectBuilder, SceneCameraBuilder, PhysicsBodySpec, SceneTransitionContext - Fluent builder for one 3D object in a Stage 11 scene transition template.
- `SceneTransitionData.cs` (414) SceneSourceRole, VertexKeyframe, SceneMeshAsset, TransformKey, SceneObjectDesc, SceneCameraKey, +4 more - Which picture a 3D mesh in a scene transition displays.
- `SceneTransitionMesh.cs` (378) SceneMeshData, VoronoiShard, Mesh - Generated 3D triangle mesh (pos3, normal3, uv2) ready for AddMesh.
