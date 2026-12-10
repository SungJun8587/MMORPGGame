# DS06B — signed patch staging

Requires .NET 8, Python 3.8+, OpenSSL. Generate an RSA key offline; distribute the public key via a trusted channel. Never put the private key or source GameData in the HTTP store. Use a fresh output directory outside the project, writable only by the release operator; mount read-only for PatchServer. HTTPS required outside loopback. Configure TLS via Kestrel or reverse proxy.

```powershell
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072 -out private.pem
openssl pkey -in private.pem -pubout -out public.pem
python Tools/PatchRelease.py --source GameData --assets C:/Deploy/GameViewer/Assets --output C:/PatchStore --key private.pem
dotnet run --project GameServer/PatchServer/Game.PatchServer.csproj -- --Patch:Root=C:/PatchStore --Patch:Release=<printed-release-id> --urls=http://127.0.0.1:5080
python Tools/Download-Patch.py --url http://127.0.0.1:5080 --key public.pem --output C:/PatchStage
```

The release builder regenerates DS03 public data from source and verifies DS04/DS06A inventories. The store contains only signed release metadata and content-addressed blobs. The release ID is SHA-256 of exact signed JSON bytes. Downloader verifies signature using an independently trusted public key, validates paths, downloads in parallel with bounded retries and verifies both final inventories. It never changes the installed game. Use an exclusive local staging parent. The server supports Range responses; the downloader currently restarts failed files and downloads all files. No rollback protection, key rotation, delta reuse, executable updates or automatic installation yet. Keep published stores immutable; switch release via deployment/restart. The server is a standalone project, not added to Game.sln. No .NET runtime test in this environment.
