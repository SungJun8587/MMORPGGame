# DS06C3D
Windows .NET 8 SDK, Python 3, OpenSSL and PowerShell required. From repository root:

```powershell
powershell -ExecutionPolicy Bypass -File .\GameTool\Scripts\Deployment\Client\Publish-GameViewerLauncher.ps1 -Output C:\Deploy\GameViewer -PatchUrl https://patch.example.com -PublicKey C:\Keys\public.pem
```
For local tests use `-Mode Development -PatchUrl http://127.0.0.1:5080`. Output parent must exist; output must not exist. Launch GameViewer.Launcher.exe or Start-GameViewerLauncher.bat. Existing two-argument mode remains. Existing Publish-GameViewer.ps1 remains unchanged for game-only publishing. The wrapper publishes separately and rejects collisions; only completed package is renamed to destination. Public key and settings are trusted installation inputs; protect them with OS permissions. Audit is limited to known file types and PEM markers, not arbitrary embedded secrets. No private key is needed. Do not publish into live install. Existing patch store creation remains separate. No Windows runtime test performed here.
