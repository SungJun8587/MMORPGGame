-- READ ONLY. Run on each candidate GameDB after applying the existing schema and 042.
-- Any nonzero unresolved counts require offline review; a zero result does not authorize release.
SELECT DATABASE() AS game_database,
       (SELECT COUNT(*) FROM gateway_startup_guard) AS persistent_guards,
       (SELECT COUNT(*) FROM world_account_session) AS account_claims,
       (SELECT COUNT(*) FROM player_ownership WHERE phase <> 0) AS nonreleased_players,
       (SELECT COUNT(*) FROM gateway_recovery WHERE recovery_phase <> 2) AS unresolved_recovery,
       (SELECT COUNT(*) FROM player_ownership o
          LEFT JOIN player_save_version v ON v.char_id=o.char_id
          LEFT JOIN players p ON p.char_id=o.char_id
          WHERE v.char_id IS NULL OR p.char_id IS NULL OR v.ownership_epoch <> o.ownership_epoch) AS inconsistent_ownership,
       (SELECT COUNT(*) FROM characters) AS characters,
       (SELECT COUNT(*) FROM character_account_gate) AS character_gates;

-- Inventory of existing producer epochs; historical records have no verified channel attribution.
SELECT world_id, server_id, instance_epoch, kind, recovery_phase, COUNT(*) AS records
FROM gateway_recovery
GROUP BY world_id, server_id, instance_epoch, kind, recovery_phase
ORDER BY world_id, server_id, instance_epoch, kind, recovery_phase;
