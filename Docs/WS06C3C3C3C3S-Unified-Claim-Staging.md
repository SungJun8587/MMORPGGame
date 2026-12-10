# WS06C-3C-3C-3C-3S — Claim staging

Default off: Admission.EnableClaimStaging (requires existing ownership preflight). Do not enable in live or shared environments. A confirmed or uncertain claim is intentionally retained; claimed cancellation and durable final release are not implemented. No gameplay activation or ACK. Existing Gateway startup guard remains unchanged.

Tests required: concurrent cancel before/during dispatch, lost Redis response, positive/negative observation, changed MySQL ownership, stale generation, control queue rejection, default-off regression. No SDK or integration execution in this environment.
