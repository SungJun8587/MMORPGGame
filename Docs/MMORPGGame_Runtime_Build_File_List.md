# MMORPGGame 실행·배포 필수 파일 목록

작성일: 2026-12-29  
기준 경로: `K:\GitHub\MMORPGGame`  
대상: Windows x64 / Release / .NET 8 (프레임워크 종속 배포 기준)

## 1. 문서 범위 및 판정 기준

이 문서는 실행에 필요한 빌드 산출물과 별도 운영 파일을 구분한 체크리스트다. 소스의 프로젝트 참조(ProjectReference), NuGet 참조(PackageReference), 실행 설정, 배포 및 수집 스크립트를 확인해 작성했다.

- **필수**: 해당 실행 방식에서 함께 배포해야 하는 파일.
- **조건부**: 해당 기능·설정·실행 방식에서 필요.
- **배포 제외 가능**: 런타임에서 사용하지 않는 개발용 파일. 단, 별도 진단/개발 목적은 예외.
- 아래 자체 DLL 목록은 소스 참조 그래프를 기반으로 확인한 목록이다. NuGet의 전체 전이 의존 DLL 및 네이티브 파일은 실제 Release publish 결과와 해당 실행 파일의 `.deps.json`으로 최종 확정해야 한다.
- 외부 런타임을 설치하는 일반 배포 기준이며 Self-contained, SingleFile, Trimmed 배포에는 목록을 그대로 적용하지 않는다.

분석 기준 파일:

| 구분 | 기준 |
|---|---|
| GameServer | GameServer(20261229-141635).zip |
| Library | Library(20261229-141721).zip |
| GameTool | GameTool(20261229-141654).zip |
| GameViewer | GameViewer(20261229-141704).zip |
| 수집/실행 | Collect-Server(4).ps1, Package-Helpers(6).ps1, Collect-XlsxConverter(4).bat, Clean-Generated.bat, Start-Client(2).bat 및 제공된 최근 패치 |
| 최신 경로 변경 | zone1.height.json의 GameViewer/Assets/Maps 이전 패치, XlsxConverter 패키지 실행/정리 패치 |

실제 Windows Release 출력 및 복원 완료된 NuGet assets는 제공되지 않았으며, 현재 분석 환경에는 dotnet CLI가 없다. 따라서 실행·컴파일 및 전이 의존성 전체 실측은 미검증 상태다.

## 2. 실행 프로젝트 요약

| 실행 프로그램 | Windows 실행 파일 | 런타임 |
|---|---|---|
| AccountServer | Game.AccountServer.exe | ASP.NET Core 8 Runtime (동일 아키텍처의 .NET 8 Runtime 포함/필요) |
| GatewayServer | Game.GatewayServer.exe | .NET 8 Runtime |
| PatchServer | Game.PatchServer.exe | ASP.NET Core 8 Runtime (동일 아키텍처의 .NET 8 Runtime 포함/필요) |
| ZoneServer | Game.ZoneServer.exe | .NET 8 Runtime |
| GameTool | GameTool.exe | .NET 8 Desktop Runtime |
| GameViewer | GameViewer.App.exe | .NET 8 Desktop Runtime |
| GameViewer Launcher | GameViewer.Launcher.exe | .NET 8 Desktop Runtime |
| GameViewer Updater | GameViewer.Updater.exe | .NET 8 Runtime |
| XlsxConverter | XlsxConverter.exe | .NET 8 Runtime |

모든 실행 프로젝트는 일반 Windows 다중 파일 배포 기준으로 동일 이름의 `.exe`, `.dll`, `.deps.json`, `.runtimeconfig.json` 네 파일을 함께 유지한다. DLL 진입점 실행(`dotnet <이름>.dll`)에서는 apphost인 EXE가 없어도 가능하지만, 현재 BAT 및 Launcher 방식은 EXE를 사용한다.

## 3. GameServer

공통 빌드 정책: GameServer의 Directory.Build.props가 공통 `Bin\Release` 출력 경로를 지정한다. PatchServer에는 프로젝트별 출력 경로 지정도 있으므로 실제 결과 확인이 필요하다. 공통 Release 폴더의 다른 실행 프로젝트 파일이나 설정을 그대로 통째로 배포하기보다는 역할별 별도 publish 또는 기존 Collect-Server 수집기를 사용한다.

### 3.1 AccountServer

**자체 빌드 산출물**

```text
Game.AccountServer.exe
Game.AccountServer.dll
Game.AccountServer.deps.json
Game.AccountServer.runtimeconfig.json
Core.Data.dll
Core.Net.dll
Core.Util.dll
Game.Generated.dll
Game.Persistence.dll
Game.Persistence.MySql.dll
Game.ZoneCommon.dll
```

- 외부 패키지: StackExchange.Redis (2.8.31), Dapper (2.1.100), MySqlConnector (공유 버전 속성으로 지정) 및 실제 복원된 전이 의존 DLL.
- 운영 설정: AccountServer 전용 `appsettings.json` (환경별 override 또는 환경 변수 사용 시 해당 설정도 필요).
- 운영 환경: DB 연결 및 인증 설정, Redis 티켓 기능 사용 시 Redis 연결 설정/서비스.
- Gateway 인증키 및 Account 인증 비밀은 운영 설정에서 안전하게 공급한다. 다른 서버의 appsettings와 섞지 않는다.
- 서버 DB 및 Redis 서비스는 빌드 DLL이 아니다.

### 3.2 GatewayServer

**자체 빌드 산출물**

```text
Game.GatewayServer.exe
Game.GatewayServer.dll
Game.GatewayServer.deps.json
Game.GatewayServer.runtimeconfig.json
Core.Data.dll
Core.Net.dll
Core.Redis.dll
Core.Util.dll
Game.Generated.dll
Game.Persistence.dll
Game.Persistence.MySql.dll
Game.ZoneCommon.dll
```

- 외부 패키지: StackExchange.Redis (2.8.31), Dapper (2.1.100), MySqlConnector 및 전이 의존 DLL.
- 설정/운영 파일:

```text
Config/
  gatewayserver_account_config.json   # 현재 수집기의 기본 실행 설정
  gatewayserver_config.json           # 대체 실행 설정
  GatewayServer.Features.json
  ServerHeartbeat.json
Persistence/
  Schema/
    *.sql                             # SchemaDir=Persistence/Schema일 때
```

- 외부 SchemaDir 설정인 경우 원래 SQL 파일 전체를 유지한다(분석한 소스에는 41개). 내장 리소스 스키마 경로를 쓰는 경우에는 외부 SQL의 필요 여부가 달라진다.
- AccountServer 및 ZoneServer 연결, DB 및 Redis 설정을 확인한다.
- GameData 경로 및 클라이언트 버전 검증 설정을 사용하는 경우 해당 데이터·버전 정책도 함께 유지한다.

### 3.3 PatchServer

**자체 빌드 산출물**

```text
Game.PatchServer.exe
Game.PatchServer.dll
Game.PatchServer.deps.json
Game.PatchServer.runtimeconfig.json
```

- 프로젝트에서 직접 선언한 NuGet 패키지 또는 내부 프로젝트 참조는 확인되지 않았다. ASP.NET Core 8 공유 런타임 필요.
- 필수 운영 설정: `Patch:Root`, `Patch:Release` (64자리 소문자 16진수 릴리스 ID).
- PatchServer 전용 appsettings.json 또는 환경 변수 Patch__Root, Patch__Release 등으로 공급한다. 분석한 소스에는 PatchServer 전용 appsettings.json이 없었다.
- 패치 저장소에는 현재 릴리스와 해당 릴리스가 참조하는 전체 blob이 있어야 한다.

```text
<Patch:Root>/
  releases/
    <release-id>/
      release.json
      release.sig
  blobs/
    <sha256>
    ...
```

- 릴리스 서명용 **개인키는 배포하지 않는다.** 패치 서버에 AccountServer의 appsettings를 복사하지 않는다.
- 클라이언트는 별도의 신뢰된 공개키로 서명을 검증한다.

### 3.4 ZoneServer

**자체 빌드 산출물**

```text
Game.ZoneServer.exe
Game.ZoneServer.dll
Game.ZoneServer.deps.json
Game.ZoneServer.runtimeconfig.json
Core.Data.dll
Core.Net.dll
Core.Redis.dll
Core.Util.dll
Game.Generated.dll
Game.Persistence.dll
Game.Persistence.MySql.dll
Game.ZoneCommon.dll
Game.ZoneCore.dll
```

- 외부 패키지: StackExchange.Redis (2.8.31), Dapper (2.1.100), MySqlConnector 및 전이 의존 DLL.
- 설정/데이터:

```text
Config/
  zoneserver_config.json
  ZoneServer.Features.json
  ServerHeartbeat.json

../GameData/                          # 현재 GameDataDir 기본 구성
  Hero.json
  Monster.json
  Spawn.json
  Manifest.json                       # 운영/Manifest 검증 설정 시
  Maps/
    zone1.map.json
    zone1.layout.json
  ...                                 # 해당 기능이 필요로 하는 전체 생성 JSON/데이터
```

- MonsterGrade, Boss, MonsterStat, BossPhase, BossAction 등 추가 데이터는 로딩 정책과 활성화된 콘텐츠에 따라 필요하다. 위 예시는 데이터 전체를 열거한 것이 아니며 기존 GameData 전체 런타임 묶음을 유지한다.
- Collect-Server는 최소 Hero.json과 Monster.json으로 데이터 원본을 검사한다. 이것만으로 전체 월드가 정상 작동한다는 의미는 아니다.
- zone1.height.json은 최근 이동 패치 기준 GameViewer 전용 자산이므로 서버 GameData의 필수 파일에서 제외한다. zone1.map.json과 zone1.layout.json은 서버에서 사용하는 파일이므로 삭제하거나 클라이언트로만 옮기지 않는다.
- DB, Redis, Gateway 연결 및 Zone의 스폰/충돌 데이터가 모두 일치해야 한다.

**MySQL 관련 공통 주의:** 배포 기준은 SkipMySql=false다. SkipMySql=true로 실제 재빌드하는 다른 구성에서는 참조 그래프가 달라질 수 있다. 운영 패키지에서 DLL을 임의 삭제해 옵션을 대체하지 않는다.

## 4. GameTool

**자체 빌드 산출물**

```text
GameTool.exe
GameTool.dll
GameTool.deps.json
GameTool.runtimeconfig.json
Core.Util.dll
Game.Generated.dll
Game.MapCore.dll
Game.ZoneCore.dll
```

외부 패키지(직접 선언):

| 패키지 | 버전 |
|---|---|
| ClosedXML | 0.105.1 |
| OpenTK | 4.8.2 |
| StbImageSharp | 2.27.13 |

위 패키지의 전이 DLL과 네이티브 라이브러리, `runtimes/` 등 publish 출력에 포함된 파일을 유지한다. OpenTK는 여러 구성 DLL로 배포되므로 OpenTK.dll 하나만으로 판단하지 않는다.

### 4.1 전체 기능 사용을 위한 파일(빌드 산출물 외)

- GameTool/Scripts 전체와 기존 상대 폴더 구조(클라이언트·서버·툴 관련 빌드, 검증, 배포, 데이터 및 자산 스크립트).
- 맵 에디터/월드 배치: GameData/Maps와 관련 GameViewer/Assets, 게임 데이터.
- 서버 실행/빌드/패키지 수집 기능: 원래 프로젝트 디렉터리, 해당 서버 실행 파일과 설정.
- 외부 도구: 기능별 .NET SDK, PowerShell, Python 및 서명 작업에 필요한 OpenSSL 등. 맵 편집/GL 미리보기에는 그래픽 드라이버가 필요하다.
- 일반 실행 경로: GameTool/Bin/Release. 저장소를 찾는 기능이 있으므로 빌드 파일만 다른 폴더로 복사하면 일부 통합 운영 기능이 동작하지 않을 수 있다.

소스 스냅샷에서 csproj가 지정한 일부 Scripts 경로와 실제 디렉터리 구조가 일치하지 않는 항목이 관찰됐다(예: Client/Build의 Test-GameTool*.ps1, Client/Assets/Atlas의 RemoveLegacyAtlas.ps1). 실제 Windows 빌드·패키지에서 필요한 스크립트가 포함되는지 확인한다. 이 문서에서는 소스 수정하지 않았다.

## 5. GameViewer

### 5.1 실제 게임 클라이언트

**자체 빌드 산출물**

```text
GameViewer.App.exe
GameViewer.App.dll
GameViewer.App.deps.json
GameViewer.App.runtimeconfig.json
GameViewer.Core.dll
Game.MapCore.dll
Core.Gfx.dll
Core.Ui.dll
Core.Net.dll
Core.Util.dll
Core.Graphics.Chunked.dll
```

- 기본 참조 그래프에서 별도 NuGet 직접 참조는 확인되지 않았다.
- UseSkia=true 구성에 한해 SkiaSharp 2.88.8 및 복원된 네이티브/전이 의존 파일을 유지한다.
- Windows/OpenGL(GDI/WGL 포함) 그래픽 드라이버 및 .NET 8 Desktop Runtime 필요.

**런타임 데이터 및 설정**

```text
Config/
  GameViewer.json
  EngineSettings.json
  GameViewer.Direct.json             # 개발/직접 연결 방식에 한해 필요
Assets/
  AssetManifest.json                 # 공식 패치/검증 배포 시
  Maps/
    Atlas.json
    zone1.height.json                # 이동 패치 반영 기준
    Zone1/
      Ground/
        ...
  ...                                # 3D 화면·캐릭터·펫·몬스터·텍스처·UI 등
GameData/
  Manifest.json                      # 공식 데이터 검증 배포 시
  Maps/
    zone1.map.json
    zone1.layout.json
  ...                                # 클라이언트 공개 데이터 묶음
```

- Assets 전체는 실제 자산 manifest/배포 정책과 일치하게 유지한다. 3D 시작 화면·캐릭터 선택·115% 크기·LOD·CM 애니메이션·GPU 명시적 비활성화 설정을 위해 기존 엔진 설정과 자산을 보존한다.
- GameData는 서버 원본 전체가 아니라 기존 허용 목록을 적용한 **클라이언트 공개용 데이터**를 사용한다. 서버 전용 설정/데이터 및 Excel 원본을 복사하지 않는다.
- GameViewer.Direct.json은 공식 Launcher 배포에는 포함하지 않는 개발 설정이다.
- Start-Client.bat의 기존 계정 접속 인자 및 working directory를 유지한다.

### 5.2 Launcher 및 Updater

공식 Launcher 방식은 `GameViewer.Launcher.exe`를 클라이언트 루트에서 시작한다. Updater는 별도 하위 폴더에 있어야 한다.

```text
GameViewer/
  GameViewer.App.exe
  ...                                # 5.1 전체 산출물
  GameViewer.Launcher.exe
  GameViewer.Launcher.dll
  GameViewer.Launcher.deps.json
  GameViewer.Launcher.runtimeconfig.json
  LauncherSettings.json
  Security/
    patch-public.pem
  Updater/
    GameViewer.Updater.exe
    GameViewer.Updater.dll
    GameViewer.Updater.deps.json
    GameViewer.Updater.runtimeconfig.json
  Config/
  Assets/
  GameData/
  Start-GameViewerLauncher.bat        # 공식 publish 스크립트 제공 실행 편의 파일
```

- Launcher/Updater 소스에서 추가 직접 NuGet 참조는 확인되지 않았다. 실제 publish에 생성되는 모든 의존 파일 유지.
- LauncherSettings.json과 Security/patch-public.pem은 기존 신뢰된 값으로 제공한다. 개인키·서버 비밀은 포함하지 않는다.
- 기존 개발 실행은 GameViewer/Bin/Release의 Launcher를 실행하는 Start-Client-Launcher.bat과 연동한다. 직접 App 실행만 사용하는 경우 Launcher/Updater 파일은 필요하지 않다. 공식 자동 업데이트 배포에서는 모두 필요하다.

## 6. XlsxConverter

**자체 빌드 산출물**

```text
XlsxConverter.exe
XlsxConverter.dll
XlsxConverter.deps.json
XlsxConverter.runtimeconfig.json
Core.Util.dll
```

- 외부 패키지: ClosedXML 0.105.1 및 모든 전이 의존 DLL.
- 입력: GameData의 Excel(.xlsx) 원본, 출력: 지정한 GameData의 생성 JSON 등.
- XlsxConverter는 빌드/운영 데이터 변환 도구이다. 이미 컴파일된 서버를 실행할 때 XlsxConverter.exe나 .gen.cs 소스 파일이 필요한 것은 아니다. 서버를 다시 빌드할 때는 생성 코드와 관련 빌드 입력이 필요할 수 있다.
- 최신 수집 스크립트는 저장소 루트의 `XlsxConverter/Bin/Release` 또는 그 하위 프레임워크/publish 디렉터리를 탐색한다. 분석한 이전 GameServer ZIP에는 XlsxConverter 프로젝트가 GameServer/XlsxConverter에 포함되어 있다. 독립 이동 후의 전체 소스는 별도로 제공되지 않아 최신 csproj 이동 경로는 실제 저장소에서 확인해야 한다.

패키지 실행 기준(최근 수집/정리 패치):

```text
Packages/
  XlsxConverter/
    XlsxConverter.exe
    XlsxConverter.dll
    XlsxConverter.deps.json
    XlsxConverter.runtimeconfig.json
    Core.Util.dll
    ...                              # ClosedXML 및 전이 DLL
  GameData/
    *.xlsx
    *.json
    Maps/
    ...
  XlsxConverter_Run.bat
  XlsxConverter_Clean_Run.bat
```

- Run: 공유 GameData를 입력 및 출력 위치로 사용.
- Clean_Run: 생성 JSON 정리 전용. 기존 예외(CombatPower.json, ZoneLink.json)와 Excel/Maps/하위 폴더를 보존하는 기존 Clean-Generated 정책을 따른다. 정리 후 Run으로 다시 생성하고 필요한 manifest를 갱신한다. 서버가 생성 데이터를 읽는 중에는 정리 작업을 실행하지 않는다.
- 실행 BAT는 편의 파일이며, EXE를 직접 적절한 인자로 실행한다면 필수 빌드 산출물은 아니다.

## 7. 권장 배포 디렉터리

현재 Collect-Server 기반 역할별 분리 및 상대 경로를 유지하는 예시:

```text
Packages/
  AccountServer/                    # Account 전용 appsettings
  GatewayServer/                    # Config, Persistence/Schema
  PatchServer/                      # Patch 전용 설정 및 패치 저장소 연결
  ZoneServer/                       # Config
  XlsxConverter/
  GameData/                         # 서버/변환 도구 공용; 클라이언트에 직접 배포 금지
  XlsxConverter_Run.bat
  XlsxConverter_Clean_Run.bat
```

GameTool 운영 환경과 GameViewer 클라이언트 배포는 별도로 유지한다. 클라이언트의 공개 GameData를 서버 Packages/GameData와 섞지 않는다. 각 서버의 BAT 및 서비스 WorkingDirectory는 역할별 폴더에 맞춘다.

## 8. 배포 제외 가능 파일 및 유의 사항

| 파일/폴더 | 분류 |
|---|---|
| *.pdb | 일반 실행에는 불필요. 오류 진단 및 스택 추적을 위해 별도 보관 권장. |
| XML 문서 주석 (*.xml) | 순수 API 문서인 경우 제외 가능. 실제 설정/데이터 XML까지 일괄 삭제 금지. |
| *.cs, *.csproj, *.sln, obj/, .vs/ | 컴파일 원본/중간 산출물. 일반 실행에는 불필요. GameTool로 빌드/편집한다면 원본 저장소는 유지. |
| *.runtimeconfig.dev.json | 일반 publish 배포에는 불필요. |
| 타 실행 프로젝트 EXE 및 해당 DLL/JSON | 해당 역할이 참조하지 않고 실행하지 않는 것이 확인되면 제외 가능. |
| *.deps.json, *.runtimeconfig.json | 삭제 금지(일반 다중 파일 방식). |
| runtimes/, 네이티브 DLL, locale 자원 DLL | 해당 publish 결과의 런타임 의존성으로 유지. |
| Config/, Assets/, GameData/ | 단순 빌드 산출물이 아니지만 기능에 필요한 런타임 파일이므로 유지. |
| Excel 원본 | XlsxConverter에는 필요. 일반 클라이언트 및 서버 실행용 빌드 파일은 아님. 기존 서버 데이터 수집 정책은 별개. |
| 서명 개인키 | 클라이언트 및 패치 서버 공개 배포에 포함 금지. |
| 실제 자격 증명 및 운영 비밀 | 소스·일반 배포 패키지에 하드코딩 금지. 운영에서 안전하게 주입. |

## 9. 실제 빌드 이후 파일 목록 검증 방법

공통 Release 폴더를 사용하면 여러 프로그램의 DLL이 섞일 수 있으므로 정확한 역할별 산출물은 별도 publish 폴더에서 추출하는 것을 권장한다. 기존 Publish-GameServer 스크립트도 Windows x64, framework-dependent, SkipMySql=false, 단일 파일·트리밍 비활성으로 publish한다.

다음 PowerShell 예시는 실제 빌드/배포 폴더의 파일 목록을 재귀적으로 MD에 저장한다. 경로만 대상 역할별로 바꾸어 실행한다(원본 파일을 변경하지 않는다).

```powershell
$dir = 'K:\GitHub\MMORPGGame\Packages\AccountServer'
$root = (Resolve-Path -LiteralPath $dir -ErrorAction Stop).Path.TrimEnd('\')
$rows = Get-ChildItem -LiteralPath $root -Recurse -File |
    Sort-Object FullName |
    ForEach-Object {
        $rel = $_.FullName.Substring($root.Length + 1)
        '- ' + $rel
    }
@('# Runtime inventory', '', $rows) |
    Set-Content -LiteralPath (Join-Path $env:TEMP 'AccountServer-runtime.md') -Encoding UTF8
```

별도 publish 예시(저장소 루트에서 실행, 각 프로그램 프로젝트/출력 경로 변경):

```powershell
$stage = Join-Path $env:TEMP ('MMORPG-Account-' + [guid]::NewGuid().ToString('N'))
dotnet publish .\GameServer\AccountServer\Game.AccountServer.csproj `
    -c Release -r win-x64 --self-contained false -o $stage `
    -p:SkipMySql=false -p:PublishSingleFile=false -p:PublishTrimmed=false
if ($LASTEXITCODE -ne 0) { throw 'Publish failed' }
Get-ChildItem -LiteralPath $stage -Recurse -File
```

위 예시는 작업 중인 서버를 시작하지 않으며 별도 임시 폴더에 publish한다. 다만 프로젝트 빌드 과정에서 생성 코드 등 원본 프로젝트의 중간 산출물이 갱신될 수 있다. Publish 후 별도의 운영 설정/데이터 보강 및 기존 패키지 검증도 필요하다.

## 10. 검증 결과 및 미검증 사항

| 항목 | 결과 |
|---|---|
| 9개 실행 프로젝트의 csproj 이름 및 내부 참조 그래프 | 정적 분석 |
| 패키지 직접 참조 및 조건부 MySQL/Skia | 정적 분석 |
| 수집/배포 스크립트의 설정·데이터·실행 경로 | 정적 분석 |
| zone1.height.json / XlsxConverter 이동 | 제공된 최근 패치 기준 반영(실제 사용자의 K: 드라이브 확인 불가) |
| 전체 외부 NuGet 전이 DLL, 정확한 MySqlConnector 버전 | 미확정(복원된 assets 및 공유 패키지 버전 정의 부재) |
| Windows Release 빌드, DLL 로딩, 프로그램 실행 | 미검증(dotnet CLI 및 실제 산출물 부재) |
| DB/Redis/패치 다운로드/3D 그래픽/맵 에디터/변환 동작 | 미검증(실제 운영 환경 필요) |

이 문서는 정적 소스 기준의 실행 패키지 체크리스트이며, 실제 빌드 파일의 완전한 실측 인벤토리는 아니다. 최종 배포는 역할별 publish 결과, deps.json 및 운영 점검을 기준으로 확정한다. 프로젝트 설정·소스·자산·배치 파일은 이 문서 작성 과정에서 수정하지 않았다.
