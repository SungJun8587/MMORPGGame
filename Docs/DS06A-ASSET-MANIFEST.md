# DS06A Asset inventory

Python 3.8+; no external dependencies. Publish-GameViewer.ps1 generates and verifies Assets/AssetManifest.json after the existing public GameData checks. Inventory is taken from the actual fresh publish output, not the source: existing MSBuild exclusions remain. The source manifest is excluded from MSBuild copying. All regular published asset files (including licenses and metadata) are covered, regardless of extension. No source assets are changed.

Commands (PowerShell):

    python Tools/AssetManifest.py generate --root C:/Deploy/GameViewer/Assets
    python Tools/AssetManifest.py verify --root C:/Deploy/GameViewer/Assets
    python Tools/AssetManifest.py diff --old C:/Old/Assets/AssetManifest.json --new C:/New/Assets/AssetManifest.json --output C:/Deploy/AssetDelta.json
    python Tools/Test-AssetManifest.py

The delta lists added/changed entries (path, size, sha256), removed paths, downloadBytes and from/to asset versions. Paths are relative to Assets. Case-only renames are represented as remove/add; future updater must handle them in staging, not delete live files. This tool does not download, copy or delete assets. Version is SHA-256 of canonical sorted-key compact UTF-8 JSON excluding assetVersion, with entries sorted by path. No timestamps. The manifest itself is excluded. Generate only on trusted, quiescent build output; verify detects mismatches but is not signature authentication. No runtime enforcement yet. Failed publish output must be discarded. Do not run generate on an installed client to repair a mismatch.

Source inventory test: 1358 files, 344160691 bytes. Actual Windows publish inventory may differ. Python unit tests passed; .NET/PowerShell unavailable in this environment. DS06B must add authenticated release metadata and staged downloads; DS06C must add activation/rollback.
