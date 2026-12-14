RQ04E-3F: Apply after RQ04E-3E. GameCanvas based on RQ04E-3D4.
Ordinary rejection: 50 ms retry for first 24 failures, then 100-2000 ms backoff. Success or map change resets streak. Existing exception and presentation failure disable behavior retained. Trace listener required for rejection messages. No GL state guard or duplicate update fix in this patch. Windows build and runtime not tested.
