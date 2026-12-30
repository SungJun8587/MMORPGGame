-- Managed split-account GameDB only. Never include in legacy embedded Schema/*.sql.
-- DatabaseProvisioner verifies offline scope, zero account/ticket rows and dependencies.
DROP TABLE accounts, game_tickets, game_ticket_gate;
