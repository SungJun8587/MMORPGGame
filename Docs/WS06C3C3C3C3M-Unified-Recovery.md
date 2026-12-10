# Unified recovery scheduler

Explicit failed-entry handoff only; no live producer yet. Maintenance loop schedules at most four concurrent attempts, with cooperative 15-second cancellation and 4–60 second backoff. Local proof and durable release progress are retained in memory; exact current binding and MySQL readback remain required. No recovery across process restart or disconnected source; partial retirement is not automatically repaired. Do not enable experimental flags. Build and integration tests not run (SDK absent).
