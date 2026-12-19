Apply after UC08CD partial. Opt-in owner only; no automatic ZoneGl activation.
Open on original GL thread, attach once per disposable offscreen pass, discard
on rejection, dispose before landscape/context. Legacy feather reused.
Shared pool across landscape layers, fixed CPU and upload shares, rotating
remainder. Time budget soft; legacy caches and base terrain are separate.
Cross-layer resident eviction is not coordinated. Small byte shares may prevent
a full row upload. Each layer has one concurrent read; no global read cap.
Later layers can warm after earlier incomplete coverage rejection.
Synchronous disposal can block; context loss and exception-safe teardown
need further work. No build or runtime tests performed.
