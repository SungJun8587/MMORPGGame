# GameTool 전체 기능·스크립트·C# 연결 관계

> 기준: GameTool(20261227-195807).zip 및 배포 메뉴 통합 패치의 C# 변경 파일. 소스 정적 분석이며 실제 UI/빌드 실행 검증은 포함하지 않습니다.
> `직접 참조`는 파일명 문자열 검색 결과입니다. 런타임 조합 경로, 리플렉션, 간접 호출은 누락될 수 있습니다.

- 메인 메뉴: **30개**
- 분석 스크립트: **46개**
- C# 파일: **124개**

## 1. 전체 메뉴 → C# 진입점 → 관련 스크립트

### 프로젝트

| 메뉴 | 직접 연결된 화면/클래스 | 해당 C#에서 직접 참조한 스크립트 |
|---|---|---|
| 프로젝트 상태 점검 | `App/ProjectHealthDialog.cs` | 직접 파일명 참조 없음 |
| 통합 개발 대시보드 / 원클릭 검증 | `App/DevelopmentDashboardDialog.cs` | 직접 파일명 참조 없음 |
| GameData 선택 | UI 내장 동작 / 별도 파일 확인 필요 | 직접 파일명 참조 없음 |

### 월드 제작

| 메뉴 | 직접 연결된 화면/클래스 | 해당 C#에서 직접 참조한 스크립트 |
|---|---|---|
| 월드 데이터 | `Editors/World/WorldDataEditor.cs` | 직접 파일명 참조 없음 |
| 경관 편집 | `Editors/Landscape/LandscapeEditor.cs` | 직접 파일명 참조 없음 |
| 청크·LOD·도로 통합 관리 | `App/WorldChunkDashboardDialog.cs` | 직접 파일명 참조 없음 |
| Zone1 돌길 편집 | `App/RoadDesignDialog.cs` | `Audit-Zone1RoadCollisions.py`, `Deploy-Zone1RoadChunks.py`, `Generate-Zone1RoadChunks.py` |

### UI·리소스 제작

| 메뉴 | 직접 연결된 화면/클래스 | 해당 C#에서 직접 참조한 스크립트 |
|---|---|---|
| UI 편집 | `Editors/Ui/LayoutEditor.cs` | 직접 파일명 참조 없음 |
| 기능창 편집 | `Editors/Ui/WindowLayoutEditor.cs` | 직접 파일명 참조 없음 |
| 아틀라스 자동 제작 | `App/AtlasStudioDialog.cs` | 직접 파일명 참조 없음 |
| Asset Manager | `App/AssetManagerDialog.cs` | 직접 파일명 참조 없음 |
| 리소스 검사 | UI 내장 동작 / 별도 파일 확인 필요 | 직접 파일명 참조 없음 |
| 이미지 인벤토리 | UI 내장 동작 / 별도 파일 확인 필요 | 직접 파일명 참조 없음 |
| Asset Audit Dashboard | UI 내장 동작 / 별도 파일 확인 필요 | 직접 파일명 참조 없음 |
| 리소스 안전 정리 | `App/ResourceCleanupDialog.cs` | 직접 파일명 참조 없음 |

### 서버 관리

| 메뉴 | 직접 연결된 화면/클래스 | 해당 C#에서 직접 참조한 스크립트 |
|---|---|---|
| 로컬 서버 관리 | `App/ServerManagerDialog.IdentityDiscovery.cs`, `App/ServerManagerDialog.ShutdownHistory.cs`, `App/ServerManagerDialog.cs`, `App/ServerManagerDialog.OperationsDashboard.cs`, `App/ServerManagerDialog.OperationsStatistics.cs`, `App/ServerManagerDialog.CrashSafety.cs`, `App/ServerManagerDialog.ProcessControl.cs`, `App/ServerManagerDialog.Monitoring.cs` | `Start-AccountStack.ps1` |
| 원격 서버 관리 (ServerFleet) | `App/ServerFleetDialog.cs` | 직접 파일명 참조 없음 |

### 빌드 관리

| 메뉴 | 직접 연결된 화면/클래스 | 해당 C#에서 직접 참조한 스크립트 |
|---|---|---|
| 서버 빌드 | `App/ProjectBuildDialog.cs` | 직접 파일명 참조 없음 |
| 클라이언트 빌드 | `App/ProjectBuildDialog.cs` | 직접 파일명 참조 없음 |
| GameTool 빌드 | `App/ProjectBuildDialog.cs` | 직접 파일명 참조 없음 |

### 배포 관리

| 메뉴 | 직접 연결된 화면/클래스 | 해당 C#에서 직접 참조한 스크립트 |
|---|---|---|
| 서버 배포 관리 | `App/DeploymentManagementDialog.cs` | 직접 파일명 참조 없음 |
| 클라이언트 배포 관리 | `App/DeploymentManagementDialog.cs` | 직접 파일명 참조 없음 |
| 정식 릴리스 관리 | `App/DeploymentManagementDialog.cs` | 직접 파일명 참조 없음 |
| 개발 패치 내보내기 | `App/DeploymentManagementDialog.cs` | 직접 파일명 참조 없음 |

### 진단·검증

| 메뉴 | 직접 연결된 화면/클래스 | 해당 C#에서 직접 참조한 스크립트 |
|---|---|---|
| GameTool 운영 통합 검사 | `App/GameToolOperationsAuditDialog.cs` | `Test-GameToolOperations.ps1` |
| 통합 진단 센터 | `App/DiagnosticCenterDialog.cs` | 직접 파일명 참조 없음 |

### 성능·로그 — 클라이언트

| 메뉴 | 직접 연결된 화면/클래스 | 해당 C#에서 직접 참조한 스크립트 |
|---|---|---|
| 클라이언트 빌드 성능 측정 | `App/BuildPerformanceDialog.cs` | `Measure-GameViewerBuildTime.ps1` |
| 클라이언트 프레임 분석 | `App/ClientFrameAnalysisDialog.cs` | 직접 파일명 참조 없음 |
| 뷰어 실행 | `App/ViewerLaunchDialog.cs` | 직접 파일명 참조 없음 |

### 성능·로그 — GameTool

| 메뉴 | 직접 연결된 화면/클래스 | 해당 C#에서 직접 참조한 스크립트 |
|---|---|---|
| GameTool 실행 로그 | `App/ExecutionLogDashboardDialog.cs` | 직접 파일명 참조 없음 |

## 2. C# 파일별 스크립트 직접 참조 역색인

아래 표는 배포 기능뿐 아니라 **모든 기능 영역**의 C# 참조를 포함합니다. `GameTool.csproj`는 C# 호출이 아닌 프로젝트 파일 복사/포함 참조이므로 별도로 구분합니다.

| C# 파일 | 스크립트 (참조 줄) |
|---|---|
| `App/AccountStackStartDialog.cs` | `Start-AccountStack.ps1`:42 |
| `App/BuildPerformanceDialog.cs` | `Measure-GameViewerBuildTime.ps1`:79, `Measure-GameViewerBuildTime.ps1`:81 |
| `App/BuildVerificationDialog.cs` | `Verify-GameSolutionBuild.ps1`:65, `Verify-GameSolutionBuild.ps1`:67, `Verify-GameSolutionBuild.ps1`:79 |
| `App/ClientDataAuditDialog.cs` | `manage_asset_manifest.py`:108, `manage_asset_manifest.py`:138, `manage_game_data_manifest.py`:107, `manage_game_data_manifest.py`:138 |
| `App/ClientDataDeploymentDialog.cs` | `Cache-ClientData.py`:112, `Export-ClientData.py`:67, `Export-ClientData.py`:71, `Export-ClientData.py`:105 |
| `App/GameToolOperationsAuditDialog.cs` | `Test-GameToolOperations.ps1`:104 |
| `App/GatewayFailoverAuditDialog.cs` | `inspect_gateway_failover_state.py`:59 |
| `App/IntegrationHealthDialog.cs` | `Audit-GameToolScripts.py`:32, `Build-GameViewer.ps1`:29, `Clear-ClientBuildCache.py`:33, `Measure-GameViewerBuildTime.ps1`:27, `Publish-GameServer.ps1`:31, `Publish-GameViewer.ps1`:30, `Remove-LegacyMapAssets.ps1`:34, `Verify-GameSolutionBuild.ps1`:28 |
| `App/LauncherPublishDialog.cs` | `Publish-GameViewerLauncher.ps1`:57 |
| `App/LocalProcessStopDialog.cs` | `Stop-LocalGameProcesses.ps1`:47 |
| `App/OfficialPublishDialog.cs` | `Publish-GameServer.ps1`:68, `Publish-GameViewer.ps1`:68 |
| `App/PatchReleaseManagerDialog.cs` | `Reissue-PatchRelease.py`:115, `Verify-LauncherPackage.py`:61, `Verify-ServerPackage.py`:62, `create_patch_release.py`:59, `create_patch_release.py`:136 |
| `App/RoadDesignDialog.cs` | `Audit-Zone1RoadCollisions.py`:121, `Deploy-Zone1RoadChunks.py`:132, `Generate-Zone1RoadChunks.py`:120 |
| `App/ScriptAuditDialog.cs` | `Audit-GameToolScripts.py`:28 |
| `App/ScriptOperationsDialog.cs` | `Clear-ClientBuildCache.py`:72, `Publish-AllGameServers.ps1`:68, `Remove-LegacyMapAssets.ps1`:70 |
| `App/ServerManagerDialog.cs` | `Start-AccountStack.ps1`:413 |
| `App/ServerPackageManagerDialog.cs` | `Publish-GameServer.ps1`:58, `Verify-ServerPackage.py`:59 |
| `App/ViewerBuildDialog.cs` | `Build-GameViewer.ps1`:66, `Build-GameViewer.ps1`:68, `Build-GameViewer.ps1`:80 |

## 3. 스크립트 → 전체 C# 호출 위치

| 스크립트 경로 | C# 직접 참조 |
|---|---|
| `Scripts/Client/Build/Build-GameViewer.ps1` | `App/ViewerBuildDialog.cs:66`, `App/ViewerBuildDialog.cs:68`, `App/ViewerBuildDialog.cs:80`, `App/IntegrationHealthDialog.cs:29` |
| `Scripts/Client/Build/Clear-ClientBuildCache.py` | `App/IntegrationHealthDialog.cs:33`, `App/ScriptOperationsDialog.cs:72` |
| `Scripts/Client/Build/Verify-GameSolutionBuild.ps1` | `App/BuildVerificationDialog.cs:65`, `App/BuildVerificationDialog.cs:67`, `App/BuildVerificationDialog.cs:79`, `App/IntegrationHealthDialog.cs:28` |
| `Scripts/Client/Data/Cache/Cache-ClientData.py` | `App/ClientDataDeploymentDialog.cs:112` |
| `Scripts/Client/Data/Export/Export-ClientData.py` | `App/ClientDataDeploymentDialog.cs:67`, `App/ClientDataDeploymentDialog.cs:71`, `App/ClientDataDeploymentDialog.cs:105` |
| `Scripts/Client/Data/Manifest/manage_asset_manifest.py` | `App/ClientDataAuditDialog.cs:108`, `App/ClientDataAuditDialog.cs:138` |
| `Scripts/Client/Data/Manifest/manage_game_data_manifest.py` | `App/ClientDataAuditDialog.cs:107`, `App/ClientDataAuditDialog.cs:138` |
| `Scripts/Client/Data/Sync/Sync-ClientData.py` | 직접 참조 미검출 (미사용 확정 아님) |
| `Scripts/Client/Deployment/Patch/Reissue-PatchRelease.py` | `App/PatchReleaseManagerDialog.cs:115` |
| `Scripts/Client/Deployment/Patch/Verify-LauncherPackage.py` | `App/PatchReleaseManagerDialog.cs:61` |
| `Scripts/Client/Deployment/Patch/Verify-ServerPackage.py` | `App/ServerPackageManagerDialog.cs:59`, `App/PatchReleaseManagerDialog.cs:62` |
| `Scripts/Client/Deployment/Patch/create_patch_release.py` | `App/PatchReleaseManagerDialog.cs:59`, `App/PatchReleaseManagerDialog.cs:136` |
| `Scripts/Client/Deployment/Publish-GameViewer.ps1` | `App/OfficialPublishDialog.cs:68`, `App/IntegrationHealthDialog.cs:30` |
| `Scripts/Client/Deployment/Publish-GameViewerLauncher.ps1` | `App/LauncherPublishDialog.cs:57` |
| `Scripts/Client/Deployment/Start-GameViewerLauncher.bat` | 직접 참조 미검출 (미사용 확정 아님) |
| `Scripts/Client/Diagnostics/Analyze-ClientFrameLog.ps1` | 직접 참조 미검출 (미사용 확정 아님) |
| `Scripts/Client/Diagnostics/Analyze-Performance.py` | 직접 참조 미검출 (미사용 확정 아님) |
| `Scripts/Client/Diagnostics/Measure-GameViewerBuildTime.ps1` | `App/BuildPerformanceDialog.cs:79`, `App/BuildPerformanceDialog.cs:81`, `App/IntegrationHealthDialog.cs:27` |
| `Scripts/Client/Map/Remove-LegacyMapAssets.ps1` | `App/IntegrationHealthDialog.cs:34`, `App/ScriptOperationsDialog.cs:70` |
| `Scripts/Client/Map/Zone1Roads/Audit-Zone1RoadCollisions.py` | `App/RoadDesignDialog.cs:121` |
| `Scripts/Client/Map/Zone1Roads/Deploy-Zone1RoadChunks.py` | `App/RoadDesignDialog.cs:132` |
| `Scripts/Client/Map/Zone1Roads/Generate-Zone1RoadChunks.py` | `App/RoadDesignDialog.cs:120` |
| `Scripts/Server/Configuration/Initialize-ServerConfig.py` | 직접 참조 미검출 (미사용 확정 아님) |
| `Scripts/Server/Configuration/Test-ServerConfig.py` | 직접 참조 미검출 (미사용 확정 아님) |
| `Scripts/Server/Configuration/Verify-ServerConfig.py` | 직접 참조 미검출 (미사용 확정 아님) |
| `Scripts/Server/Configuration/server_config_bundle.py` | 직접 참조 미검출 (미사용 확정 아님) |
| `Scripts/Server/Data/Test-ServerDataBundle.py` | 직접 참조 미검출 (미사용 확정 아님) |
| `Scripts/Server/Data/server_data_bundle.py` | 직접 참조 미검출 (미사용 확정 아님) |
| `Scripts/Server/Deployment/Publish-AllGameServers.ps1` | `App/ScriptOperationsDialog.cs:68` |
| `Scripts/Server/Deployment/Publish-GameServer.ps1` | `App/OfficialPublishDialog.cs:68`, `App/ServerPackageManagerDialog.cs:58`, `App/IntegrationHealthDialog.cs:31` |
| `Scripts/Server/Deployment/Test-ServerDeployment.py` | 직접 참조 미검출 (미사용 확정 아님) |
| `Scripts/Server/Deployment/server_deployment.py` | 직접 참조 미검출 (미사용 확정 아님) |
| `Scripts/Server/Diagnostics/Gateway/Test-GatewayFailoverReport.py` | 직접 참조 미검출 (미사용 확정 아님) |
| `Scripts/Server/Diagnostics/Gateway/inspect_gateway_failover_state.py` | `App/GatewayFailoverAuditDialog.cs:59` |
| `Scripts/Server/Process/Start-AccountStack.ps1` | `App/AccountStackStartDialog.cs:42`, `App/ServerManagerDialog.cs:413` |
| `Scripts/Server/Process/Stop-LocalGameProcesses.ps1` | `App/LocalProcessStopDialog.cs:47` |
| `Scripts/Server/Process/Test-GameServerProcess.py` | 직접 참조 미검출 (미사용 확정 아님) |
| `Scripts/Server/Process/game_server_supervisor.py` | 직접 참조 미검출 (미사용 확정 아님) |
| `Scripts/Server/Test-ServerScriptLayout.py` | 직접 참조 미검출 (미사용 확정 아님) |
| `Scripts/Tool/Diagnostics/Audit-GameToolScripts.py` | `App/ScriptAuditDialog.cs:28`, `App/IntegrationHealthDialog.cs:32` |
| `Scripts/Tool/Diagnostics/Test-GameToolScriptsAudit.py` | 직접 참조 미검출 (미사용 확정 아님) |
| `Scripts/Tool/Tests/Test-GameToolBuild.ps1` | 직접 참조 미검출 (미사용 확정 아님) |
| `Scripts/Tool/Tests/Test-GameToolIntegration.ps1` | 직접 참조 미검출 (미사용 확정 아님) |
| `Scripts/Tool/Tests/Test-GameToolOperations.ps1` | `App/GameToolOperationsAuditDialog.cs:104` |
| `Scripts/Tool/Tests/Test-GameViewerConfigMove.py` | 직접 참조 미검출 (미사용 확정 아님) |
| `Scripts/Tool/Tests/Test-GameViewerToolsCleanup.py` | 직접 참조 미검출 (미사용 확정 아님) |

## 4. 기존 스크립트별 상세 설명

이하에는 각 스크립트의 목적, 인수, 다른 스크립트와의 참조 관계 및 주의사항을 유지했습니다.

---

## 스크립트별 상세 목록

## Client 영역 (22개)

### `Build-GameViewer.ps1`

- **위치:** `Scripts/Client/Build/Build-GameViewer.ps1`
- **역할:** GameViewer.App 프로젝트의 Debug/Release 빌드 또는 게시를 수행합니다. 복원 생략, 출력 경로, binlog 옵션을 받습니다.
- **GameTool C# 직접 참조:** `App/ViewerBuildDialog.cs` (줄 66, 68, 80); `App/IntegrationHealthDialog.cs` (줄 29); `GameTool.csproj` (줄 23)
- **다른 스크립트에서 파일명 참조:** 검색되지 않음
- **소스에서 확인한 주요 인수/옵션:** `Configuration`, `NoRestore`, `Publish`, `PublishDirectory`, `RepositoryRoot`, `BinLog`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Clear-ClientBuildCache.py`

- **위치:** `Scripts/Client/Build/Clear-ClientBuildCache.py`
- **역할:** 오래된 클라이언트 빌드 캐시를 조사·정리합니다. 실제 삭제는 --apply 및 --offline 조건을 요구합니다.
- **GameTool C# 직접 참조:** `App/IntegrationHealthDialog.cs` (줄 33); `App/ScriptOperationsDialog.cs` (줄 72); `GameTool.csproj` (줄 21)
- **다른 스크립트에서 파일명 참조:** 검색되지 않음
- **소스에서 확인한 주요 인수/옵션:** `--root`, `--days`, `--max-mib`, `--apply`, `--offline`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Verify-GameSolutionBuild.ps1`

- **위치:** `Scripts/Client/Build/Verify-GameSolutionBuild.ps1`
- **역할:** GameServer 솔루션의 Release/Debug 빌드를 확인하고 선택적으로 Viewer 및 Core 테스트를 포함합니다.
- **GameTool C# 직접 참조:** `App/BuildVerificationDialog.cs` (줄 65, 67, 79); `App/IntegrationHealthDialog.cs` (줄 28); `GameTool.csproj` (줄 22)
- **다른 스크립트에서 파일명 참조:** 검색되지 않음
- **소스에서 확인한 주요 인수/옵션:** `Configuration`, `IncludeViewerApp`, `IncludeCoreTests`, `RepositoryRoot`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Cache-ClientData.py`

- **위치:** `Scripts/Client/Data/Cache/Cache-ClientData.py`
- **역할:** 검토된 클라이언트 데이터 내보내기에 콘텐츠 해시 기반 캐시를 적용합니다.
- **GameTool C# 직접 참조:** `App/ClientDataDeploymentDialog.cs` (줄 112)
- **다른 스크립트에서 파일명 참조:** 검색되지 않음
- **소스에서 확인한 주요 인수/옵션:** `--pointer`, `--destination`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Export-ClientData.py`

- **위치:** `Scripts/Client/Data/Export/Export-ClientData.py`
- **역할:** 서버 데이터에서 공개 허용 필드만 새 클라이언트 데이터 디렉터리로 내보냅니다.
- **GameTool C# 직접 참조:** `App/ClientDataDeploymentDialog.cs` (줄 67, 71, 105)
- **다른 스크립트에서 파일명 참조:** `Scripts/Client/Data/Cache/Cache-ClientData.py`, `Scripts/Client/Deployment/Patch/create_patch_release.py`, `Scripts/Client/Deployment/Publish-GameViewer.ps1`, `Scripts/Server/Data/server_data_bundle.py`
- **소스에서 확인한 주요 인수/옵션:** `--source`, `--output`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `manage_asset_manifest.py`

- **위치:** `Scripts/Client/Data/Manifest/manage_asset_manifest.py`
- **역할:** 배포된 Assets 트리의 파일 목록·해시를 관리하며 안전한 경로를 검사합니다.
- **GameTool C# 직접 참조:** `App/ClientDataAuditDialog.cs` (줄 108, 138)
- **다른 스크립트에서 파일명 참조:** `Scripts/Client/Deployment/Publish-GameViewer.ps1`
- **소스에서 확인한 주요 인수/옵션:** `--root`, `--old`, `--new`, `--output`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `manage_game_data_manifest.py`

- **위치:** `Scripts/Client/Data/Manifest/manage_game_data_manifest.py`
- **역할:** 클라이언트/서버 데이터 파일 목록과 해시를 결정적으로 생성·검사합니다.
- **GameTool C# 직접 참조:** `App/ClientDataAuditDialog.cs` (줄 107, 138)
- **다른 스크립트에서 파일명 참조:** `Scripts/Client/Data/Cache/Cache-ClientData.py`, `Scripts/Client/Deployment/Publish-GameViewer.ps1`
- **소스에서 확인한 주요 인수/옵션:** `--root`, `--scope`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Sync-ClientData.py`

- **위치:** `Scripts/Client/Data/Sync/Sync-ClientData.py`
- **역할:** 검토된 JSON 데이터만 대상에 동기화하고 무관한 리소스는 삭제하지 않습니다.
- **GameTool C# 직접 참조:** 검색되지 않음
- **다른 스크립트에서 파일명 참조:** `Scripts/Client/Data/Cache/Cache-ClientData.py`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Reissue-PatchRelease.py`

- **위치:** `Scripts/Client/Deployment/Patch/Reissue-PatchRelease.py`
- **역할:** 보관된 서명 릴리스를 새 시퀀스로 재발행하며 클라이언트 워터마크 하향을 방지합니다.
- **GameTool C# 직접 참조:** `App/PatchReleaseManagerDialog.cs` (줄 115)
- **다른 스크립트에서 파일명 참조:** `Scripts/Tool/Tests/Test-GameToolOperations.ps1`
- **소스에서 확인한 주요 인수/옵션:** `--sequence`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Verify-LauncherPackage.py`

- **위치:** `Scripts/Client/Deployment/Patch/Verify-LauncherPackage.py`
- **역할:** 런처 배포 패키지에서 링크, 민감 파일 확장자, 서버 전용 테이블 등 위험 요소를 검사합니다. 일반적인 비밀정보 스캐너는 아닙니다.
- **GameTool C# 직접 참조:** `App/PatchReleaseManagerDialog.cs` (줄 61)
- **다른 스크립트에서 파일명 참조:** `Scripts/Client/Deployment/Publish-GameViewerLauncher.ps1`, `Scripts/Tool/Tests/Test-GameToolOperations.ps1`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Verify-ServerPackage.py`

- **위치:** `Scripts/Client/Deployment/Patch/Verify-ServerPackage.py`
- **역할:** 서버 게시 결과물의 역할/런타임별 필수 구조를 검사합니다. 비밀정보 전체 탐지 기능은 아닙니다.
- **GameTool C# 직접 참조:** `App/ServerPackageManagerDialog.cs` (줄 59); `App/PatchReleaseManagerDialog.cs` (줄 62)
- **다른 스크립트에서 파일명 참조:** `Scripts/Server/Deployment/Publish-GameServer.ps1`, `Scripts/Server/Deployment/server_deployment.py`, `Scripts/Tool/Tests/Test-GameToolOperations.ps1`
- **소스에서 확인한 주요 인수/옵션:** `--root`, `--role`, `--rid`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `create_patch_release.py`

- **위치:** `Scripts/Client/Deployment/Patch/create_patch_release.py`
- **역할:** 검토된 공개 데이터와 게시 리소스로 서명된 불변 패치 릴리스를 생성합니다.
- **GameTool C# 직접 참조:** `App/PatchReleaseManagerDialog.cs` (줄 59, 136)
- **다른 스크립트에서 파일명 참조:** `Scripts/Tool/Tests/Test-GameToolOperations.ps1`
- **소스에서 확인한 주요 인수/옵션:** `--sequence`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Publish-GameViewer.ps1`

- **위치:** `Scripts/Client/Deployment/Publish-GameViewer.ps1`
- **역할:** GameViewer.App를 Release 게시하고 필수 설정·게임 데이터·리소스 포함 여부를 확인합니다.
- **GameTool C# 직접 참조:** `App/OfficialPublishDialog.cs` (줄 68); `App/IntegrationHealthDialog.cs` (줄 30); `GameTool.csproj` (줄 24)
- **다른 스크립트에서 파일명 참조:** `Scripts/Client/Deployment/Publish-GameViewerLauncher.ps1`
- **소스에서 확인한 주요 인수/옵션:** `Output`, `RepositoryRoot`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Publish-GameViewerLauncher.ps1`

- **위치:** `Scripts/Client/Deployment/Publish-GameViewerLauncher.ps1`
- **역할:** 패치 URL과 공개키를 사용해 GameViewer 런처 패키지를 생성하며 배포 모드를 검증합니다.
- **GameTool C# 직접 참조:** `App/LauncherPublishDialog.cs` (줄 57)
- **다른 스크립트에서 파일명 참조:** 검색되지 않음
- **소스에서 확인한 주요 인수/옵션:** `Output`, `PatchUrl`, `PublicKey`, `Mode`, `Matches`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Start-GameViewerLauncher.bat`

- **위치:** `Scripts/Client/Deployment/Start-GameViewerLauncher.bat`
- **역할:** 현재 배치 파일 디렉터리의 GameViewer.Launcher.exe를 시작합니다.
- **GameTool C# 직접 참조:** 검색되지 않음
- **다른 스크립트에서 파일명 참조:** `Scripts/Client/Deployment/Publish-GameViewerLauncher.ps1`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Analyze-ClientFrameLog.ps1`

- **위치:** `Scripts/Client/Diagnostics/Analyze-ClientFrameLog.ps1`
- **역할:** 프레임 로그를 분석합니다. 입력 경로가 없으면 로컬 GameViewer 로그 중 최신 파일을 선택합니다.
- **GameTool C# 직접 참조:** `GameTool.csproj` (줄 20)
- **다른 스크립트에서 파일명 참조:** 검색되지 않음
- **소스에서 확인한 주요 인수/옵션:** `Path`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Analyze-Performance.py`

- **위치:** `Scripts/Client/Diagnostics/Analyze-Performance.py`
- **역할:** 클라이언트 성능 측정 자료를 분석하는 Python 진단 도구입니다.
- **GameTool C# 직접 참조:** 검색되지 않음
- **다른 스크립트에서 파일명 참조:** 검색되지 않음
- **소스에서 확인한 주요 인수/옵션:** `--output`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Measure-GameViewerBuildTime.ps1`

- **위치:** `Scripts/Client/Diagnostics/Measure-GameViewerBuildTime.ps1`
- **역할:** GameViewer 빌드 시간을 측정하는 PowerShell 진단 도구입니다.
- **GameTool C# 직접 참조:** `App/BuildPerformanceDialog.cs` (줄 79, 81); `App/IntegrationHealthDialog.cs` (줄 27); `GameTool.csproj` (줄 19)
- **다른 스크립트에서 파일명 참조:** 검색되지 않음
- **소스에서 확인한 주요 인수/옵션:** `NoRestore`, `Detailed`, `Configuration`, `RepositoryRoot`, `Runs`, `MaxCpuCount`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Remove-LegacyMapAssets.ps1`

- **위치:** `Scripts/Client/Map/Remove-LegacyMapAssets.ps1`
- **역할:** 구형 맵 리소스 제거 작업을 수행하는 스크립트입니다. 실행 전 참조 및 삭제 대상을 확인해야 합니다.
- **GameTool C# 직접 참조:** `App/IntegrationHealthDialog.cs` (줄 34); `App/ScriptOperationsDialog.cs` (줄 70); `GameTool.csproj` (줄 32)
- **다른 스크립트에서 파일명 참조:** 검색되지 않음
- **소스에서 확인한 주요 인수/옵션:** `Apply`, `Root`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Audit-Zone1RoadCollisions.py`

- **위치:** `Scripts/Client/Map/Zone1Roads/Audit-Zone1RoadCollisions.py`
- **역할:** Zone1 도로 청크의 충돌·배치 상태를 감사합니다.
- **GameTool C# 직접 참조:** `App/RoadDesignDialog.cs` (줄 121)
- **다른 스크립트에서 파일명 참조:** 검색되지 않음
- **소스에서 확인한 주요 인수/옵션:** `--design`, `--texture`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Deploy-Zone1RoadChunks.py`

- **위치:** `Scripts/Client/Map/Zone1Roads/Deploy-Zone1RoadChunks.py`
- **역할:** 생성된 Zone1 도로 청크를 실제 데이터 위치에 반영합니다.
- **GameTool C# 직접 참조:** `App/RoadDesignDialog.cs` (줄 132)
- **다른 스크립트에서 파일명 참조:** 검색되지 않음
- **소스에서 확인한 주요 인수/옵션:** `--confirm`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Generate-Zone1RoadChunks.py`

- **위치:** `Scripts/Client/Map/Zone1Roads/Generate-Zone1RoadChunks.py`
- **역할:** Zone1 도로 경로 및 교차로 설정을 바탕으로 청크를 생성합니다.
- **GameTool C# 직접 참조:** `App/RoadDesignDialog.cs` (줄 120)
- **다른 스크립트에서 파일명 참조:** `Scripts/Client/Map/Zone1Roads/Audit-Zone1RoadCollisions.py`
- **소스에서 확인한 주요 인수/옵션:** `--design`, `--landscape`, `--output`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

## Server 영역 (17개)

### `Initialize-ServerConfig.py`

- **위치:** `Scripts/Server/Configuration/Initialize-ServerConfig.py`
- **역할:** 서버 설정 번들을 초기화하는 명령행 진입점입니다.
- **GameTool C# 직접 참조:** 검색되지 않음
- **다른 스크립트에서 파일명 참조:** `Scripts/Server/Test-ServerScriptLayout.py`
- **소스에서 확인한 주요 인수/옵션:** `--output`, `--secrets`, `--release`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Test-ServerConfig.py`

- **위치:** `Scripts/Server/Configuration/Test-ServerConfig.py`
- **역할:** 서버 설정 관련 테스트를 실행합니다.
- **GameTool C# 직접 참조:** 검색되지 않음
- **다른 스크립트에서 파일명 참조:** 검색되지 않음
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Verify-ServerConfig.py`

- **위치:** `Scripts/Server/Configuration/Verify-ServerConfig.py`
- **역할:** 서버 설정 번들의 형식과 유효성을 검증하는 진입점입니다.
- **GameTool C# 직접 참조:** 검색되지 않음
- **다른 스크립트에서 파일명 참조:** `Scripts/Server/Test-ServerScriptLayout.py`
- **소스에서 확인한 주요 인수/옵션:** `--root`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `server_config_bundle.py`

- **위치:** `Scripts/Server/Configuration/server_config_bundle.py`
- **역할:** 서버 설정 번들의 공통 구현과 역할 정의를 제공합니다.
- **GameTool C# 직접 참조:** 검색되지 않음
- **다른 스크립트에서 파일명 참조:** `Scripts/Server/Test-ServerScriptLayout.py`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Test-ServerDataBundle.py`

- **위치:** `Scripts/Server/Data/Test-ServerDataBundle.py`
- **역할:** 서버 데이터 번들 검증 테스트를 실행합니다.
- **GameTool C# 직접 참조:** 검색되지 않음
- **다른 스크립트에서 파일명 참조:** 검색되지 않음
- **소스에서 확인한 주요 인수/옵션:** `--source`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `server_data_bundle.py`

- **위치:** `Scripts/Server/Data/server_data_bundle.py`
- **역할:** 서버 데이터 번들 검증과 파일 안전성 검사를 위한 공통 모듈입니다.
- **GameTool C# 직접 참조:** 검색되지 않음
- **다른 스크립트에서 파일명 참조:** `Scripts/Server/Test-ServerScriptLayout.py`
- **소스에서 확인한 주요 인수/옵션:** `--source`, `--output`, `--secrets`, `--release`, `--root`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Publish-AllGameServers.ps1`

- **위치:** `Scripts/Server/Deployment/Publish-AllGameServers.ps1`
- **역할:** 전체 게임 서버 게시 작업을 수행하는 PowerShell 진입점입니다.
- **GameTool C# 직접 참조:** `App/ScriptOperationsDialog.cs` (줄 68)
- **다른 스크립트에서 파일명 참조:** `Scripts/Server/Test-ServerScriptLayout.py`
- **소스에서 확인한 주요 인수/옵션:** `Output`, `Runtime`, `SelfContained`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Publish-GameServer.ps1`

- **위치:** `Scripts/Server/Deployment/Publish-GameServer.ps1`
- **역할:** 선택된 게임 서버의 게시 결과물을 생성하는 PowerShell 진입점입니다.
- **GameTool C# 직접 참조:** `App/OfficialPublishDialog.cs` (줄 68); `App/ServerPackageManagerDialog.cs` (줄 58); `App/IntegrationHealthDialog.cs` (줄 31); `GameTool.csproj` (줄 25)
- **다른 스크립트에서 파일명 참조:** `Scripts/Server/Deployment/Publish-AllGameServers.ps1`, `Scripts/Server/Test-ServerScriptLayout.py`, `Scripts/Tool/Tests/Test-GameToolOperations.ps1`
- **소스에서 확인한 주요 인수/옵션:** `RepositoryRoot`, `Role`, `Output`, `Runtime`, `SelfContained`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Test-ServerDeployment.py`

- **위치:** `Scripts/Server/Deployment/Test-ServerDeployment.py`
- **역할:** 서버 배포 로직에 대한 테스트를 수행합니다.
- **GameTool C# 직접 참조:** 검색되지 않음
- **다른 스크립트에서 파일명 참조:** 검색되지 않음
- **소스에서 확인한 주요 인수/옵션:** `--source`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `server_deployment.py`

- **위치:** `Scripts/Server/Deployment/server_deployment.py`
- **역할:** 서버 배포 동작을 위한 Python 공통 구현입니다.
- **GameTool C# 직접 참조:** 검색되지 않음
- **다른 스크립트에서 파일명 참조:** `Scripts/Server/Test-ServerScriptLayout.py`
- **소스에서 확인한 주요 인수/옵션:** `--rid`, `--root`, `--key`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Test-GatewayFailoverReport.py`

- **위치:** `Scripts/Server/Diagnostics/Gateway/Test-GatewayFailoverReport.py`
- **역할:** 게이트웨이 장애 전환 보고서/검사 로직의 테스트입니다.
- **GameTool C# 직접 참조:** 검색되지 않음
- **다른 스크립트에서 파일명 참조:** `Scripts/Tool/Tests/Test-GameToolOperations.ps1`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `inspect_gateway_failover_state.py`

- **위치:** `Scripts/Server/Diagnostics/Gateway/inspect_gateway_failover_state.py`
- **역할:** mysql CLI를 통해 게이트웨이 장애 전환 관련 SQL 상태를 읽기 전용으로 조사합니다. 장애 전환 실행 권한을 부여하지 않습니다.
- **GameTool C# 직접 참조:** `App/GatewayFailoverAuditDialog.cs` (줄 59)
- **다른 스크립트에서 파일명 참조:** `Scripts/Tool/Tests/Test-GameToolOperations.ps1`
- **소스에서 확인한 주요 인수/옵션:** `--defaults-file`, `--database`, `--mysql`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Start-AccountStack.ps1`

- **위치:** `Scripts/Server/Process/Start-AccountStack.ps1`
- **역할:** Account/Gateway/Zone 서버 프로세스 시작을 관리하고 AccountStack.json의 로그 설정을 읽습니다.
- **GameTool C# 직접 참조:** `App/AccountStackStartDialog.cs` (줄 42); `App/ServerManagerDialog.cs` (줄 413)
- **다른 스크립트에서 파일명 참조:** `Scripts/Server/Test-ServerScriptLayout.py`
- **소스에서 확인한 주요 인수/옵션:** `TrustDevelopmentCertificate`, `Configuration`, `settings`, `message`, `config`, `name`, `path`, `value`, `source`, `destination`, `exe`, `arguments`, `entry`, `hostName`, `port`, `gc`, `endpoint`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Stop-LocalGameProcesses.ps1`

- **위치:** `Scripts/Server/Process/Stop-LocalGameProcesses.ps1`
- **역할:** GameServer 또는 GameViewer 관련 로컬 프로세스를 실행 경로 검증 후 종료합니다.
- **GameTool C# 직접 참조:** `App/LocalProcessStopDialog.cs` (줄 47)
- **다른 스크립트에서 파일명 참조:** `Scripts/Server/Test-ServerScriptLayout.py`
- **소스에서 확인한 주요 인수/옵션:** `Confirmed`, `Mode`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Test-GameServerProcess.py`

- **위치:** `Scripts/Server/Process/Test-GameServerProcess.py`
- **역할:** 게임 서버 프로세스 감독기 동작을 테스트합니다.
- **GameTool C# 직접 참조:** 검색되지 않음
- **다른 스크립트에서 파일명 참조:** 검색되지 않음
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `game_server_supervisor.py`

- **위치:** `Scripts/Server/Process/game_server_supervisor.py`
- **역할:** 단일 호스트 서버 프로세스 감독 기능을 구현합니다.
- **GameTool C# 직접 참조:** 검색되지 않음
- **다른 스크립트에서 파일명 참조:** `Scripts/Server/Test-ServerScriptLayout.py`
- **소스에서 확인한 주요 인수/옵션:** `--root`, `--role`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Test-ServerScriptLayout.py`

- **위치:** `Scripts/Server/Test-ServerScriptLayout.py`
- **역할:** GameTool 서버 스크립트 경로와 과거 Tools 경로 참조를 읽기 전용으로 검사합니다.
- **GameTool C# 직접 참조:** 검색되지 않음
- **다른 스크립트에서 파일명 참조:** 검색되지 않음
- **소스에서 확인한 주요 인수/옵션:** `--check`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

## Tool 영역 (7개)

### `Audit-GameToolScripts.py`

- **위치:** `Scripts/Tool/Diagnostics/Audit-GameToolScripts.py`
- **역할:** GameTool 스크립트 목록, 해시, 레거시 경로 사용 등을 읽기 전용으로 감사합니다.
- **GameTool C# 직접 참조:** `App/ScriptAuditDialog.cs` (줄 28); `App/IntegrationHealthDialog.cs` (줄 32); `GameTool.csproj` (줄 31)
- **다른 스크립트에서 파일명 참조:** `Scripts/Tool/Diagnostics/Test-GameToolScriptsAudit.py`
- **소스에서 확인한 주요 인수/옵션:** `--root`, `--json`, `--plan`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Test-GameToolScriptsAudit.py`

- **위치:** `Scripts/Tool/Diagnostics/Test-GameToolScriptsAudit.py`
- **역할:** 스크립트 감사 도구의 회귀 테스트입니다.
- **GameTool C# 직접 참조:** 검색되지 않음
- **다른 스크립트에서 파일명 참조:** 검색되지 않음
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Test-GameToolBuild.ps1`

- **위치:** `Scripts/Tool/Tests/Test-GameToolBuild.ps1`
- **역할:** GameTool 프로젝트 빌드와 필수 구성 파일을 점검합니다.
- **GameTool C# 직접 참조:** 검색되지 않음
- **다른 스크립트에서 파일명 참조:** `Scripts/Tool/Tests/Test-GameToolOperations.ps1`
- **소스에서 확인한 주요 인수/옵션:** `ProjectRoot`, `Configuration`, `SkipBuild`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Test-GameToolIntegration.ps1`

- **위치:** `Scripts/Tool/Tests/Test-GameToolIntegration.ps1`
- **역할:** GameTool 통합 기능에 필요한 소스 파일과 구성을 점검합니다.
- **GameTool C# 직접 참조:** 검색되지 않음
- **다른 스크립트에서 파일명 참조:** `Scripts/Tool/Tests/Test-GameToolOperations.ps1`
- **소스에서 확인한 주요 인수/옵션:** `ProjectRoot`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Test-GameToolOperations.ps1`

- **위치:** `Scripts/Tool/Tests/Test-GameToolOperations.ps1`
- **역할:** GameTool 운영 점검을 수행하고 선택적으로 게이트웨이 테스트/빌드를 실행합니다.
- **GameTool C# 직접 참조:** `App/GameToolOperationsAuditDialog.cs` (줄 104)
- **다른 스크립트에서 파일명 참조:** 검색되지 않음
- **소스에서 확인한 주요 인수/옵션:** `RepositoryRoot`, `RunGatewayTests`, `RunBuild`, `Configuration`
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Test-GameViewerConfigMove.py`

- **위치:** `Scripts/Tool/Tests/Test-GameViewerConfigMove.py`
- **역할:** GameViewer 설정 경로 이전 관련 테스트입니다. 참조 대상 Migration 스크립트 존재 여부 확인이 필요합니다.
- **GameTool C# 직접 참조:** 검색되지 않음
- **다른 스크립트에서 파일명 참조:** 검색되지 않음
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

### `Test-GameViewerToolsCleanup.py`

- **위치:** `Scripts/Tool/Tests/Test-GameViewerToolsCleanup.py`
- **역할:** GameViewer 구형 Tools 정리 관련 테스트입니다. 참조 대상 Migration 스크립트 존재 여부 확인이 필요합니다.
- **GameTool C# 직접 참조:** 검색되지 않음
- **다른 스크립트에서 파일명 참조:** 검색되지 않음
- **주의:** 실행 전 입력 경로·출력 경로·쓰기/삭제 여부·외부 의존성을 확인하세요. 테스트 파일은 운영 배포 명령으로 취급하지 마세요.

## 보조 파일 (실행 스크립트 제외)

- `Scripts/Client/Data/Export/ClientDataPolicy.json` — 클라이언트 데이터 내보내기 정책
- `Scripts/Client/Data/Manifest/__pycache__/manage_game_data_manifest.cpython-312.pyc` — Python 캐시 바이트코드(배포/버전관리 제외 권장)
- `Scripts/Client/Map/Zone1Roads/Junctions.json` — 도로 경로·교차로 설정
- `Scripts/Client/Map/Zone1Roads/RoadPaths.json` — 도로 경로·교차로 설정
- `Scripts/Client/Map/Zone1Roads/StoneTexture.png` — 도로 리소스 이미지
- `Scripts/Server/Process/AccountStack.json` — 서버 실행 스택 로깅 설정

## 점검 및 개선 권고

1. C# 직접 참조가 없는 스크립트는 삭제하지 말고, 다른 스크립트의 호출/CLI/테스트/외부 배치 사용 여부를 먼저 조사하세요.
2. `Scripts/Tool/Tests/Test-GameViewerConfigMove.py`와 `Test-GameViewerToolsCleanup.py`가 참조하는 `Scripts/Tool/Migration/Cleanup` 경로는 현재 ZIP에서 별도 존재 여부를 점검해야 합니다.
3. `Scripts/Client/Data/Manifest/__pycache__`의 `.pyc`는 생성 산출물이므로 소스 배포에서 제외하는 것이 좋습니다.
4. 배포 기능은 `패키지 생성 → 검증 → 전송 → 프로세스 실행 → 상태 확인`을 서로 다른 단계로 기록하고, 각 단계의 성공 여부를 분리 표시하세요.
5. 스크립트 경로는 `GameTool/Scripts`를 단일 기준으로 사용하고 기존 `Tools` 경로를 재도입하지 마세요.

## 문서 생성 범위

- 본 문서는 원본 ZIP에 포함된 모든 실행 스크립트를 열거하고 C# 직접 참조 파일과 검색된 줄 번호를 기록합니다.
- 통합 패치의 `ToolHome.cs`, `DeploymentManagementDialog.cs`를 포함해 호출 관계를 검색했습니다.
- 파일명 문자열이 없는 동적 실행, PowerShell 함수 호출, Python 모듈 import 관계 전체를 완전한 런타임 호출 그래프로 보증하지 않습니다.
