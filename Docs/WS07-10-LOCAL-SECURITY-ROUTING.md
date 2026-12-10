# Local security and routing guard

Apply after WS07_08_Routing_Readiness and WS07_10_Client_Discovery.
All Gateway listeners now require literal loopback IPs, including development. Set IP and ZoneIP to 127.0.0.1 in the active Gateway config before starting. This is containment, not TLS. No remote connections are supported by this patch.
Client relay checks the current router node, registration sequence and exact session under ZoneLock. Detach refuses to release a slot without an exact recorded binding. This is local routing hardening, not cross-Gateway routing. Singleton protection remains unchanged. Per-packet router locking may increase contention; benchmark before deployment.
No .NET SDK was available: compile, run and test zone restart, late packets, concurrent detach and reentry before use.
