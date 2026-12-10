# WS06C-3C-2A: Admission response timeout

Experimental distributed admission only. A 15-second monotonic deadline starts before exposing the enter packet. Maintenance checks it under the client ZoneLock, serializing against normal response and detach. Timeout uses existing DetachFromZone (including save tracking), requests leave retries, and never directly releases Redis capacity. Late responses are ignored by existing route checks. Normal response clears deadline. Missing client requests leave retry. Existing configuration remains disabled.

Manual tests: normal response before deadline; lost response; response racing timeout; disconnect during wait; replaced Zone connection; lost leave ACK. Verify no direct Redis release on timeout, one local slot return, and no late success after detach. No SDK or Redis runtime available; not compiled or executed. Unclaimed recovery, retry backpressure and durable recovery remain open.
