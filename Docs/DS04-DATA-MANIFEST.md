# DS04 — Data manifests

Python 3.8+, no external packages. Run from repository root.

```
python Tools/GameDataManifest.py generate --root GameData --scope server
python Tools/GameDataManifest.py verify --root GameData --scope server
python Tools/Export-ClientData.py --source GameData --output ClientDataPreview
python Tools/GameDataManifest.py verify --root ClientDataPreview --scope client
python Tools/Test-GameDataManifest.py
```

Server inventory covers JSON files recursively, excluding root Manifest.json itself; Excel authoring sources and converter stamps are excluded. Regenerate after converting or editing data, with writers stopped. Client export generates its own manifest inside the staging directory before promotion; existing MSBuild JSON glob copies it. Publish verifies the client manifest and compares every file (including manifest) against a fresh DS03 export. Never distribute the server manifest to clients.

Schema 1: scope, files (sorted relative POSIX paths, byte size, lowercase SHA-256), dataVersion (SHA-256 of UTF-8 canonical JSON of schemaVersion, scope and files, sorted keys, compact separators, no ASCII escaping). No timestamps; identical bytes yield identical versions. Server and client versions intentionally differ. DS05 should compare expected public version, not server version.

Verification detects changed, missing or additional JSON files; client scope rejects non-JSON files. It is not a signature or authenticity guarantee. Assets are outside scope. No runtime login enforcement yet. Use stable snapshots, not concurrent writers. Python tests and actual export verified; .NET and PowerShell execution not verified.
