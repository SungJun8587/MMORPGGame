# CFG32-H~J — 동시 프로세스 격리 검증

## 적용 기준
CFG32 Actual Process Rehearsal Integrated Patch 적용 상태. ZIP을 MMORPGGame 루트에 덮어쓴다.
C# 변경 파일은 UTF-8 BOM. 기존 SQL/관리 DB 구성/마이그레이션 변경 없음.

## 검증 구조
- AccountServer 1개: 중앙 AccountDB, Global Redis. 명시적으로 선택한 3개 테스트 경로에 대해서만 Redis ticket 발급/소비.
- Group1: Gateway101/Zone1 + Gateway102/Zone1. GameDB 공유, Group Redis 공유, Gateway lease 분리.
- Group2: Gateway201/Zone1. GameDB 및 Redis 독립.
- DB별 단일 기존 persistent startup guard를 실험용 그룹 anchor로 유지하고 정확한 채널 shadow claim을 추가한다. 동시에 실행하는 경우에만 fixture 내부에서 이 경로 사용. 정상/managed 시작은 기존 제한이 유지된다.
- 채널별 producer run/epoch 확인, Redis lease/SQL 증거, Global heartbeat 7개, TLS API를 통한 단일 중앙계정 확인, ticket 경로 혼용 및 replay 거부.
- Zone journal의 알려진 다른 fixture 경로 lock만 관찰할 수 있다. 자기 경로 lock, 미해결 파일, alias는 기존대로 차단. Gateway journal 예약경로는 비어 있어야 하며 replay/write-behind는 여전히 비활성.
- 종료 후 all-process exit 및 supervisor 증거 확인, strict recovery inventory, DB별 anchor와 채널별 guard의 독립 제거, epoch 회전. 같은 그룹의 첫 채널을 회전할 때 그룹 anchor를 유지하고 마지막 채널 회전 후에만 제거한다.
- process fixture 명령은 정확한 localhost:23306 recovery_test 및 cfg32_process fixture 데이터베이스에만 적용; 운영 관리 명령 아님.

## 실행
서버를 정상 종료 확인. Docker Desktop, .NET SDK, GameData, 기존 개발 HTTPS 인증서가 필요하다.
개발 HTTPS 인증서가 신뢰되지 않으면 라이브 API 검증이 실패한다. 검증 자체에서 TLS 검사 우회나 인증서를 자동 신뢰하지 않는다.

PowerShell (repo root):

    powershell -NoProfile -ExecutionPolicy Bypass -File .\GameTest\RecoveryIntegrationTests\Run-RecoveryTests.ps1 -Apply -IncludeProcessRehearsal

Managed DB 읽기 전용 OfflineCheck까지 원한다면 기존 명령:

    .\Check-TopologyOffline.bat -IncludeProcessRehearsal

배치가 없는 경우:

    powershell -NoProfile -ExecutionPolicy Bypass -File .\GameTool\Scripts\Server\Process\Check-TopologyOffline.ps1 -IncludeProcessRehearsal

기존 6회 단일경로 실제 실행 후 동시 7-process 실행 2회가 추가된다. 총 32회 서버 프로세스 실행을 목표로 한다.
기대 로그(실제 실행 결과 아님):

    [CONCURRENT REHEARSAL] epoch=3; one Account + three Gateway + three Zone
    [STACK READY] All registered servers are ready.
    [CONCURRENT LIVE PASS] ...
    [PROCESS RESTART PASS] g1/c1/gw101: epoch 3 -> 4
    [PROCESS RESTART PASS] g1/c2/gw102: epoch 3 -> 4
    [PROCESS RESTART PASS] g2/c1/gw201: epoch 3 -> 4
    ...
    [CONCURRENT REHEARSAL PASS] Two seven-process cycles...

실패하면 runner는 disposable Compose 및 증거를 보존한다.
GameServer/Runtime/TopologyRehearsal/mmorpg-recovery-*/ 에서 확인한다.
원인 확인 전 guard/저널/컨테이너 강제 삭제 금지.

## 제한
현재 패치는 격리 fixture용이다. managed DB 다중 채널 운영, 실제 게임 캐릭터 저장/채널 전환,
외부 writer fence, Gateway journal write/replay, zone writer의 완전한 producer coverage,
독립 channel crash/자동 재시작은 승인하거나 구현 완료하지 않았다.
Windows/.NET/Docker 실행이 제공되지 않은 편집 환경에서 소스 및 ZIP 구조를 확인했으며
사용자 환경의 실제 실행 로그가 필요하다.
