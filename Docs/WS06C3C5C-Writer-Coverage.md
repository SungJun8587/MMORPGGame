# WS06C-3C-5C Writer coverage

Nullable writer_coverage_version is set to 1 only on new acquisitions by the explicit integration-mode writer. It is a writer declaration, not proof of complete history or external fencing. Existing rows remain NULL. MarkAccountExposure rejects missing attempt IDs for marked accounts. Preflight requires the marker and uses the existing connection and transaction for history validation. No release or startup replay is enabled.

Manual tests: apply migration twice; verify legacy acquisition remains NULL; tracked acquisition stores 1; missing attempt exposure fails without mutation; valid attempt succeeds; legacy preflight rejects; current producer rejects; old lease present rejects. Run existing recovery integration suite. Redis zone observation and external fencing remain required. No runtime tests executed.
