# WS06C-3C-3D-3

Experimental only. Zone final retry sets a sticky activation fence before sending the authenticated final wire. Gateway checks the exact durable receipt and Released ownership before calling Redis ReleaseRemovedAsync with the original session and character. Redis claim identity is retained for idempotent retry. Admission stays Exposed deliberately until final retirement is implemented; no final ACK, account release or travel barrier removal is added.

Required tests: delayed activation after final send; wrong claim; lost Redis reply; duplicate final; replacement link; MySQL failure; concurrent cancellation; process restart. No SDK or integration test executed. Keep experimental flags disabled.
