RQ04E-3C: optional flat GPU ground + CPU transparent overlay composition.
Apply after RQ04E-3B. Existing callers unchanged.
ZoneGl.Present optional gpuGround and transparentOverlay require a complete CPU fallback overlay,
same-size premultiplied GPU texture in the current display context, and a separate transparent
CPU overlay without ground. Perspective ground path is unchanged. Borrowed handle is consumed
synchronously; producer must keep it valid until Present returns. No GPU readback added.
Caller integration is NOT included: GameCanvas must produce both layers and arrange the
producer/display context lifetime. Existing callers do not activate hybrid composition.
GL draw errors on the ground pass clear the target and select the full CPU fallback.
Existing overlay upload/post/UI error behavior is unchanged. Windows build and runtime untested.
