Apply after RQ04E3D1 and earlier patches.
Experimental adapter only; not enabled by GameCanvas.
Inside GpuGroundRenderer.TryRender callback construct adapter with shake offsets,
call MapScene.DrawGround(adapter, view, firstFrame), return adapter.Accepted.
Dispose adapter after callback. Reject entire GPU pass on unsupported operations.
Do not invoke twice without accounting for MapScene update/LOD side effects.
Full-image sampling uses GL_LINEAR/CLAMP_TO_EDGE, not GDI bicubic/TileFlipXY.
Unsupported shapes, clipping, cropped images, attributes and clear reject pass.
Caller must restore GL state and implement CPU fallback before activation.
Windows build and runtime not tested.
