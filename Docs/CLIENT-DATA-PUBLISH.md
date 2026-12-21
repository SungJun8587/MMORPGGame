# Client data publishing

GameServer/GameData remains authoritative. GameViewer/App/ClientGameData.props selects the tables read by GameViewer and map/height/layout JSON. Assets remain separate. Optional missing tables are not fabricated. Build and publish copy data beside the executable. Existing root BAT files intentionally continue to use live server data for development. For standalone deployment run `powershell -ExecutionPolicy Bypass -File .\GameTool\Scripts\Deployment\Client\Publish-GameViewer.ps1 -Output C:\Deploy\Viewer` (new directory). Run GameViewer.App.exe from that directory. Requires .NET 8 Desktop Runtime on the client. No Excel source is published. This is a file allowlist, not field-level sanitization; review table contents before public release. Rebuild/publish after changing server data. Use a fresh publish directory to avoid stale files.

Optional tables absent in current source: Enhance, EquipUpgrade, Growth, GrowthReward
