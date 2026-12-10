# WS06C-3C-3C-3A — combined admission wire codec

Apply after WS06C3C3C2. OwnedEnter (1120) grows from 48 to 80 bytes; OwnedEnterAck (1123) from 58 to 90. Append generation and reservation GUIDs in that order. Existing strict-size parsers remain unchanged. The combined decoder checks the outer header and size, reconstructs the original header on a bounded stack buffer, then uses the existing owned parser. Gateway correlation checks the expected entry (including HeroId), source, generation and reservation. No dispatch or activation is enabled. World/zone remain connection context, not wire fields.

Validation plan (not executed): round trip both packet types; reject truncated/oversized/wrong-type headers, zero GUIDs, zero epoch/session/character, invalid ACK status and nonfinite coordinates; reject mismatched expected HeroId, generation, reservation and source. Legacy readers must reject combined packets. Combined readers must reject legacy packets. Verify existing startup guards remain enabled.

Remaining: prepare identity before dispatch, durable ownership acquisition, Redis claim, combined handlers, cancellation and final receipt correlation after reservation release. Do not enable experimental ownership or distributed admission. No schema changes.
