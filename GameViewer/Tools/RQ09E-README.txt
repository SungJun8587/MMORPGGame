RQ09E - optional HQ promotion scheduling
Apply after RQ09D. Authored painter order is unchanged.
Round-robin first eligible layer; nearest visible ready HQ with preview is selected.
Before the selected optional upgrade succeeds, other optional upgrades retain preview.
High maintenance: at most one optional promotion per draw pass. Normal: existing byte budget after first.
Mandatory HQ without preview remains drawable and consumes byte budget, but does not consume optional first slot.
Selection advances on attempts, not final presentation; GPU probe/fallback may advance cursor.
Backend cache reset can defer optional upgrades until next pass. No crossfade.
Windows build and runtime/FPS not tested.
