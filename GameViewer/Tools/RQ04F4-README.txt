RQ04F4 directional prefetch
Apply after RQ04F2 and RQ04F3. Replaces LandscapeGround.cs from F2 only.
Camera velocity deadband 0.05 world units/sample; reversal reset at speed >=4 world units/s; smoothed speed deadband 2 units/s. Prediction horizon 0.35s unchanged; radial lead capped by configured margin. Ranking uses same offset as envelope. Existing visible priority, decode slots and budgets unchanged. Running jobs are not cancelled. Windows build and runtime not tested.
