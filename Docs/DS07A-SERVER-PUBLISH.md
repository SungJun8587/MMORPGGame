# DS07A — Independent binary publish

Requires .NET 8 SDK, Python 3 and PowerShell. Run sequentially; the existing Directory.Build.props shares build output across projects. Do not run concurrent builds against the same checkout. Use a trusted fresh checkout and trusted output parent, with no concurrent writers.

```powershell
.\GameTool\Scripts\Server\Publish-GameServer.ps1 -Role GatewayServer -Output C:\Deploy\GatewayServer
.\GameTool\Scripts\Server\Publish-AllGameServers.ps1 -Output C:\Deploy\Servers -Runtime linux-x64 -SelfContained
```

Output must not exist; parent must exist. Each publish uses a sibling staging directory and moves it into place after structural verification. All-server publish exposes the final directory only after all four pass. No existing deployment is overwritten. Framework-dependent packages require .NET 8 runtime (ASP.NET Core runtime for Account/Patch); self-contained still requires OS native dependencies. Linux transfer must preserve executable permissions (or use dotnet DLL with installed runtime).

**Binary-only, not ready to start.** appsettings and Features JSON are intentionally removed; provision reviewed role-specific configuration and secrets separately (DS07B), server GameData and verified versions (DS07C), PatchStore separately. Do not start using defaults. Existing MySQL migration SQL embedded in Game.Persistence.dll remains intact. No changes to startup guards, ownership, ports or server code. No multi-Gateway activation.

Verifier checks structural inventory, expected runtime metadata and known forbidden file names/types; it is not a comprehensive secret scanner, signature check or runtime compatibility test. No Docker image is produced. Cross-RID publish requires runtime packs/NuGet access. Actual .NET and PowerShell execution must be validated on the target build machine.
