# WS06C-3C-3D-14: Partial handoff rollback

A provisional UnifiedPending is removed by exact key/value if preparation or early registry promotion fails. No entry packet has escaped PrepareUnifiedAdmission on that path. The coordinator finally block retains the early restore fence, retires its local route if still exact, and publishes Failed. No Redis or MySQL ownership is released by this rollback. Successful promotion is unchanged.

Validation scenarios (not executed): gate busy, packet build exception, ownership changed before promotion, exact early removal failure, successful promotion, disconnect during handoff. Verify one recovery owner and no duplicate slot release.

Limitations: disconnect before promotion can still leave final-save barriers; account claim retirement, send exceptions after promotion, recovery arbitration and restart recovery remain open. Keep experimental ownership disabled. No .NET SDK available.
