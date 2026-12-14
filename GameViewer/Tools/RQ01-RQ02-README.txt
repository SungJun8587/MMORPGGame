RQ01/RQ02: existing Ctrl+F10 HUD extended with held-frame and slow-paint counts.
Enable Diagnostics.EnablePerformanceLog in EngineSettings.json.
Collect %LOCALAPPDATA%\GameViewer\Logs\frame-*.log from a fresh run.
Test 30 seconds stationary, 30 seconds moving, 30 seconds combat.
RQ held counts repeated stable-map presentation attempts; not GPU completion.
slowPaint counts CPU paint >=33.333ms. presentAtWorst includes post-present bookkeeping.
No graphics settings changed. No terrain assets changed.
Based on GameViewer(8).zip; merge if local GameCanvas.cs differs.
