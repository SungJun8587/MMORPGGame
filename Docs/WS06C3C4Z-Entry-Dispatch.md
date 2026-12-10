# Entry dispatch fence

Migration 037 leaves old attempts NULL (unknown). New attempts start 0. Before any legacy entry, unified Redis reservation, or non-distributed durable ownership reservation, commit 0 -> 1. The original coordinator finally attempts 0 -> 2 only; armed, linked, unknown or stale attempts cannot close. A failed/ambiguous arm never authorizes external effects. No restart replay or account release is enabled. Strict coverage intentionally still rejects closed unlinked attempts until writer coverage and release transaction are verified.

Tests: run existing Run-RecoveryTests.ps1; check arm/close exclusion, linked attempts, migration of historical NULL, failed/ambiguous commit, disconnect and process kill. Tests not executed in authoring environment.
