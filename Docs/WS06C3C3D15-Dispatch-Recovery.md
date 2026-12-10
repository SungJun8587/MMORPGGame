# WS06C-3C-3D-15

Handle initial/retry Send false, exceptions and negative ACK via exact-binding detach recovery. No direct durable release. Early failures remain owned by early coordinator. Startup guards unchanged.

Validation required: build, negative ACK, initial/retry send false/throw, concurrent success ACK, disconnect, node replacement, active final save and never-activated cancellation. No runtime validation performed.
