# CFG31 HF1-D Producer Provisioning 2 + HF1-E 초기 등록 검증

## 범위

- 기존 HF1-D read-only preflight(`GameTest/TopologyReadiness/Probes.cs`)를 함께 포함한다.
- DatabaseMigrator에 `provision-producers`, `verify-producers`를 추가한다. 기존 init/migrate/validate/backup 등은 변경하지 않는다.
- 그룹 하나의 모든 구성 채널(비활성 포함)을 하나의 InnoDB 트랜잭션으로 초기 등록한다. 현재 topology는 group1/channel1/gateway101, group1/channel2/gateway102, group2/channel1/gateway201이다.
- 등록은 `producer_identity`와 `gateway_recovery_producer_scope`에 INSERT만 수행한다. 최초 epoch=1. 기존 identity, epoch, scope, 플레이어 데이터, Redis, 설정 파일 및 과거 migration 파일은 수정하지 않는다.
- 정확한 미사용 초기 등록을 재실행하면 그대로 보존한다. 부분 등록, 다른 토폴로지, orphan, 이미 소비된 epoch, 생산자 관련 과거 이력, 활성 소유권, 미승인 journal receipt 또는 startup guard가 발견되면 중단한다. 자동 보정/재등록/삭제/epoch 증가는 없다.
- Verify는 선택한 그룹의 관리 스키마 및 미사용 초기 등록을 읽기 전용으로 검사한다.
- 로컬 supervisor lock과 migration advisory lock, transaction-local guard slot을 사용한다. 이 임시 slot은 자체 owner와 id로만 같은 트랜잭션에서 제거한다. 기존 durable startup guard는 절대 해제하지 않는다.
- 이 잠금은 모든 외부 writer의 차단을 보장하지 않는다. 별도의 외부 fencing이 필요하다. 기존 group claim diagnostic 플래그는 false여야 한다. 진단 실행, 채널 활성화, production mode 전환, 다중 Gateway admission, 자동 guard 해제, 자동 epoch rotation은 포함하지 않는다.

## 반영

1. 기존 CFG31 HF1-D 패치 적용본과 20261231-142527 DatabaseMigrator 소스에 이 ZIP의 상대 경로를 그대로 덮어쓴다.
2. 모든 Account/Gateway/Zone 서버와 외부 writer, 자동 재시작 작업을 중지하고 DB/Redis 환경변수를 현재 PowerShell 프로세스에 설정한다. 다른 호스트의 writer도 별도로 차단한다. 복구 저널/Redis/이전 실행 marker를 확인한다. 현재 DB 백업을 확보한다.
3. 아래를 저장소 루트에서 실행한다. 단계가 실패하면 다음 단계로 넘어가지 않는다.

```powershell
Set-Location K:\GitHub\MMORPGGame
$project = '.\DatabaseMigrator\DatabaseMigrator.csproj'
$probeProject = @(Get-ChildItem '.\GameTest\TopologyReadiness' -Filter '*.csproj' -File)
if ($probeProject.Count -ne 1) { throw 'TopologyReadiness project not found or ambiguous' }
dotnet build $project -c Release
if ($LASTEXITCODE -ne 0) { throw 'DatabaseMigrator build failed' }
dotnet build $probeProject[0].FullName -c Release
if ($LASTEXITCODE -ne 0) { throw 'TopologyReadiness build failed' }
# Run in a child PowerShell so an execution policy change is process-local.
powershell -NoProfile -ExecutionPolicy Bypass -File .\GameTool\Scripts\Server\Process\Start-TopologyStack.ps1 -Mode OfflineCheck
if ($LASTEXITCODE -ne 0) { throw 'Offline check failed' }
$common = @('--config', '.\GameServer\Config', '--migration-root', '.\DatabaseMigrator')
foreach ($id in 1,2) {
    dotnet run --project $project -c Release --no-build -- provision-producers @common --group $id
    if ($LASTEXITCODE -ne 0) { throw "Group $id plan failed" }
}
```

계획 결과와 백업, 외부 fencing을 확인한 뒤에만 아래 실제 등록을 실행한다. 그룹별 트랜잭션이며 두 DB 사이에는 분산 트랜잭션이 없다. group2가 실패할 경우 group1의 성공한 등록은 유지된다.

```powershell
foreach ($id in 1,2) {
    dotnet run --project $project -c Release --no-build -- provision-producers @common --group $id --server-root '.\GameServer' --apply --offline
    if ($LASTEXITCODE -ne 0) { throw "Group $id registration failed; inspect before retry" }
    dotnet run --project $project -c Release --no-build -- verify-producers @common --group $id
    if ($LASTEXITCODE -ne 0) { throw "Group $id verify failed" }
}
powershell -NoProfile -ExecutionPolicy Bypass -File .\GameTool\Scripts\Server\Process\Start-TopologyStack.ps1 -Mode OfflineCheck
if ($LASTEXITCODE -ne 0) { throw 'Final offline check failed' }
```

예상 결과(초기 빈 DB 기준, 실제 실행 결과 아님):
- game01: producer_identity 2개, gateway_recovery_producer_scope 2개.
- game02: 각각 1개.
- 모두 instance_epoch=1; gateway_diagnostic_run 0개; persistent startup guard 추가 없음.
- AccountDB에는 쓰지 않음.
- 재실행: `[PASS] Existing exact initial registration preserved`.
- `[PASS] Read-only initial registration verified`는 초기 등록 상태 확인이며 서버 운영 승인 또는 외부 fencing 증명이 아니다.

## 별도 격리 테스트

`GameTest/ProducerProvisioningSmoke` 프로젝트는 production DB를 사용할 수 없다. 기존 recovery integration Docker 환경과 별도로 테스트 전용 MySQL 8을 127.0.0.1:23306에서 실행하고, 비어 있는 DB `mmorpg_recovery_test_producer` 및 사용자 `recovery_test`를 준비한다. 테스트 사용자에게 이 전용 DB의 schema 생성/ALTER 및 DML 권한을 부여한다. 해당 접속 문자열을 기존 `CORE_DATA_TEST_DB` 환경변수에 넣는다. 관리 DB 비밀번호를 사용하지 않는다.

```powershell
dotnet run --project .\GameTest\ProducerProvisioningSmoke\Game.ProducerProvisioningSmoke.csproj -c Release -- --apply-fixture
```

이 테스트는 44개 game schema를 별도 DB에 생성하고 등록 전 검증 실패, persistent guard 보호, 두 번째 매핑 실패 시 전체 롤백, 정상 등록, 중복 실행 무변경, 조회 검증, 잘못된 scope, 이미 사용된 epoch, 부분 등록 차단을 실행한다. 결과 확인을 위해 fixture는 남긴다. 실제 group DB에서 테스트하지 않는다.

## 확인 범위

패치 작성 환경에는 dotnet SDK/MySQL/Redis 런타임이 없으므로 C# 빌드, 테스트 및 사용자 DB 실행을 수행하지 않았다. 정적 검증: 기존 migration 46개 manifest checksum, topology 3개 route, SQL table 및 unique key 참조, insert-only 등록 정책, C# UTF-8 BOM, csproj XML, ZIP 추출 검사. 사용자의 최신 Windows 환경에서 반드시 빌드 및 OfflineCheck를 실행해야 한다.
