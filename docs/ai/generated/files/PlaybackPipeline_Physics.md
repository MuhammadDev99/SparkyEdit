# PlaybackPipeline/Physics (generated file list)

## PlaybackPipeline/Physics/
- `PhysicsMath.cs` (444) V3, M3, Q, Mx, BvhNode, Mesh, +1 more - Math for the Physics effect: vectors, 3x3 matrices, quaternions, Euler conversion, triangle meshes with a BVH, closest point helpers.
- `PhysicsOffset.cs` (457) PhysicsOffset - The Physics effect. The clip falls under gravity and is stopped by the other clips of the same timeline (3D objects, models, and video / image / text layers; flat 2D clips collide with flat 2D clips only).
- `PhysicsSimulation.cs` (627) PhysicsSettings, BodyDef, Pose, ColliderPose, Contact, ContactBuf, +3 more - Rigid body vs triangle meshes: sub-stepped, speculative contacts (no tunnelling), sequential impulses with Coulomb friction, restitution, sleeping.
